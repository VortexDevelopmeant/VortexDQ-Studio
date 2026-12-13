from __future__ import annotations

import os
import sqlite3
import time
from collections.abc import Callable
from datetime import datetime
from typing import Any
from urllib.parse import parse_qsl, urlencode, urlsplit, urlunsplit

import structlog
from pydantic import ValidationError
from PySide6.QtCore import Qt, QThreadPool, QTimer, Slot
from PySide6.QtGui import QImage, QPixmap
from PySide6.QtWidgets import (
    QComboBox,
    QFrame,
    QGridLayout,
    QHBoxLayout,
    QLabel,
    QLineEdit,
    QMainWindow,
    QPushButton,
    QScrollArea,
    QStackedWidget,
    QTableWidget,
    QTableWidgetItem,
    QVBoxLayout,
    QWidget,
)

from .components import (
    AudioChannel,
    CreatorCard,
    StatusPill,
    Timeline,
    VideoSurface,
    panel,
)
from .config import AppConfig, ObsConfig, media_read_stream_name
from .credentials import (
    MEDIA_PUBLISH_TOKEN_SERVICE,
    MEDIA_READ_TOKEN_SERVICE,
    OBS_CREDENTIAL_SERVICE,
    SRT_CREDENTIAL_SERVICE,
    delete_credential,
    get_credential,
    get_relay_token,
    set_credential,
)
from .director import CreatorPrioritizer, DecisionEngine, EventDetector, SceneSelector
from .event_store import EventStore
from .feed_worker import SrtFeedWorker
from .media_publisher import (
    MediaPublisherConfig,
    MediaPublisherWorker,
    build_publish_credential_account,
    list_dshow_devices,
)
from .obs_controller import ObsController
from .relay_client import (
    RelayClient,
    RelayClientError,
    validate_relay_client_id,
)
from .remote_gateway import RemoteGateway
from .remote_sessions import (
    REMOTE_MEDIA_CREDENTIAL_SERVICE,
    RemoteParticipant,
    RemoteSessionError,
    RemoteSessionManager,
)
from .task_runner import BackgroundTask

logger = structlog.get_logger(__name__)
LOCAL_FEED_UDP_PORT_START = 31000


class MainWindow(QMainWindow):
    PAGE_NAMES = (
        "Overview",
        "Live Production",
        "Go Live",
        "Stream Sources",
        "Scene Manager",
        "Audio Mixer",
        "Creator Management",
        "Recording",
        "Analytics",
        "Settings",
        "Remote Sessions",
    )

    def __init__(self, config: AppConfig):
        super().__init__()
        self.config = config
        self.obs = ObsController(config.obs)
        self.event_store = EventStore(config.database_path)
        self.remote_sessions = RemoteSessionManager(
            config.database_path,
            config.settings.remote_sessions,
        )
        self._recovered_remote_participants = (
            self.remote_sessions.recover_interrupted_feeds()
        )
        self.remote_gateway: RemoteGateway | None = None
        self.remote_workers: dict[str, SrtFeedWorker] = {}
        self._remote_worker_generation: dict[str, int] = {}
        self._pending_remote_sources: set[str] = set()
        self.remote_previews: dict[str, VideoSurface] = {}
        self._remote_rendered_ids: list[str] = []
        self._remote_invitation_signature: tuple[tuple[str, str, str], ...] = ()
        self._task_pool = QThreadPool(self)
        self._task_pool.setMaxThreadCount(1)
        self._pending_tasks: dict[int, tuple[str, Callable[[Any], None] | None]] = {}
        self._next_task_id = 1
        self._poll_pending = False
        self._auto_reconnect = False
        self._last_connect_attempt = 0.0
        self._shutting_down = False
        self.relay_client: RelayClient | None = None
        self._relay_peers: list[str] = []
        self._relay_room = ""
        self._relay_target = ""
        self._sensitive_values: set[str] = set()
        self._feed_startup_errors: dict[int, str] = {}
        self.media_publisher: MediaPublisherWorker | None = None
        self._event_detector = EventDetector()
        self._decision_engine = DecisionEngine(
            CreatorPrioritizer([creator.name for creator in config.creators]),
            SceneSelector(dict(config.settings.director_rules)),
        )
        self._director_pending_scene: str | None = None
        self.feed_workers: list[SrtFeedWorker] = []
        self.setWindowTitle("VortexDQ Studio")
        self.resize(1280, 850)
        self.build_ui()
        self._restore_events()
        self._start_feed_workers()

        self.timer = QTimer(self)
        self.timer.timeout.connect(self.refresh_status)
        self.timer.start(2000)
        self.refresh_status()

    def build_ui(self) -> None:
        root = QWidget()
        root_layout = QHBoxLayout(root)
        root_layout.setContentsMargins(0, 0, 0, 0)
        root_layout.setSpacing(0)
        self.setCentralWidget(root)

        sidebar = QFrame()
        sidebar.setObjectName("sidebar")
        sidebar_layout = QVBoxLayout(sidebar)
        sidebar_layout.setContentsMargins(16, 22, 16, 16)
        sidebar_layout.setSpacing(7)
        brand = QLabel("VORTEXDQ")
        brand.setObjectName("brand")
        sidebar_layout.addWidget(brand)
        brand_subline = QLabel("BROADCAST STUDIO")
        brand_subline.setObjectName("brandSubline")
        sidebar_layout.addWidget(brand_subline)
        sidebar_layout.addSpacing(24)

        page_groups = (
            ("CONTROL ROOM", ("Overview", "Live Production", "Go Live", "Stream Sources")),
            (
                "PRODUCTION",
                ("Scene Manager", "Audio Mixer", "Creator Management", "Recording", "Analytics"),
            ),
            ("SYSTEM", ("Settings", "Remote Sessions")),
        )
        page_help = {
            "Overview": "Stream health, feed previews, and quick controls",
            "Live Production": "Switch the active program scene and layout",
            "Go Live": "Publish your desktop, webcam, and microphone to MediaMTX",
            "Stream Sources": "Configure creator SRT feeds and read tokens",
            "Scene Manager": "Browse and switch OBS scenes",
            "Audio Mixer": "Control creator audio inputs",
            "Creator Management": "Review configured creator sources",
            "Recording": "Start or stop local OBS recording",
            "Analytics": "Review feed diagnostics and available metrics",
            "Settings": "Connect to OBS and manage local settings",
            "Remote Sessions": "Connect to the outbound relay and inspect peers",
        }
        self.nav_buttons: dict[str, QPushButton] = {}
        for section_name, page_names in page_groups:
            section = QLabel(section_name)
            section.setObjectName("sidebarSection")
            sidebar_layout.addWidget(section)
            for label in page_names:
                button = QPushButton(label)
                button.setObjectName("navButton")
                button.setMinimumHeight(40)
                button.setToolTip(page_help[label])
                button.setCheckable(True)
                button.clicked.connect(lambda checked=False, name=label: self.navigate(name))
                sidebar_layout.addWidget(button)
                self.nav_buttons[label] = button
            sidebar_layout.addSpacing(10)
        sidebar_layout.addStretch()
        connection_label = QLabel("CONNECTION")
        connection_label.setObjectName("sidebarSection")
        sidebar_layout.addWidget(connection_label)
        self.sidebar_status = StatusPill("OBS Disconnected")
        self.sidebar_status.setObjectName("smallPill")
        sidebar_layout.addWidget(self.sidebar_status)
        root_layout.addWidget(sidebar)

        right = QWidget()
        right_layout = QVBoxLayout(right)
        right_layout.setContentsMargins(0, 0, 0, 0)
        right_layout.setSpacing(0)
        top = QFrame()
        top.setObjectName("topbar")
        top_layout = QHBoxLayout(top)
        top_layout.setContentsMargins(24, 12, 24, 12)
        workspace_stack = QVBoxLayout()
        workspace_stack.setSpacing(2)
        workspace_caption = QLabel("ACTIVE WORKSPACE")
        workspace_caption.setObjectName("eyebrow")
        workspace_stack.addWidget(workspace_caption)
        workspace = QLabel(self.config.workspace)
        workspace.setObjectName("workspace")
        workspace_stack.addWidget(workspace)
        top_layout.addLayout(workspace_stack)
        top_layout.addStretch()
        self.production_status = StatusPill("Manual control available")
        self.obs_status = StatusPill("OBS Offline")
        self.production_status.setObjectName("statusPill")
        self.obs_status.setObjectName("statusPill")
        top_layout.addWidget(self.production_status)
        top_layout.addWidget(self.obs_status)
        operator = QLabel("VortexDQ Operator")
        operator.setObjectName("operatorLabel")
        top_layout.addWidget(operator)
        right_layout.addWidget(top)

        scroll = QScrollArea()
        scroll.setWidgetResizable(True)
        scroll.setObjectName("scroll")
        self.pages = QStackedWidget()
        scroll.setWidget(self.pages)
        right_layout.addWidget(scroll)
        root_layout.addWidget(right, 1)

        self.pages.addWidget(self.create_overview())
        self.pages.addWidget(self.create_live_production())
        self.pages.addWidget(self.create_go_live())
        self.pages.addWidget(self.create_sources())
        self.pages.addWidget(self.create_scenes())
        self.pages.addWidget(self.create_audio())
        self.pages.addWidget(self.create_creators())
        self.pages.addWidget(self.create_recording())
        self.pages.addWidget(self.create_analytics())
        self.pages.addWidget(self.create_settings())
        self.pages.addWidget(self.create_remote_sessions())
        self.navigate("Overview")
        self.apply_theme()

    def create_overview(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(22, 20, 22, 24)
        layout.setSpacing(16)

        hero = QFrame()
        hero.setObjectName("heroPanel")
        hero_layout = QHBoxLayout(hero)
        hero_layout.setContentsMargins(24, 22, 24, 22)
        hero_copy = QVBoxLayout()
        eyebrow = QLabel("YOUR BROADCAST, AT A GLANCE")
        eyebrow.setObjectName("heroEyebrow")
        hero_title = QLabel("Bring the whole crew on air.")
        hero_title.setObjectName("heroTitle")
        hero_subtitle = QLabel(
            "Send your game, webcam and voice to MediaMTX, then bring your friends' "
            "feeds into OBS."
        )
        hero_subtitle.setObjectName("heroSubtitle")
        hero_subtitle.setWordWrap(True)
        hero_copy.addWidget(eyebrow)
        hero_copy.addWidget(hero_title)
        hero_copy.addWidget(hero_subtitle)
        hero_layout.addLayout(hero_copy, 1)
        hero_actions = QVBoxLayout()
        self.hero_go_live_button = QPushButton("Set up your broadcast")
        self.hero_go_live_button.setObjectName("successButton")
        self.hero_go_live_button.clicked.connect(lambda: self.navigate("Go Live"))
        self.hero_sources_button = QPushButton("Add friends' feeds")
        self.hero_sources_button.setObjectName("heroSecondaryButton")
        self.hero_sources_button.clicked.connect(lambda: self.navigate("Stream Sources"))
        hero_actions.addWidget(self.hero_go_live_button)
        hero_actions.addWidget(self.hero_sources_button)
        hero_layout.addLayout(hero_actions)
        layout.addWidget(hero)

        steps_panel, steps_layout = panel("A simple setup")
        steps_grid = QGridLayout()
        steps_grid.setHorizontalSpacing(12)
        steps = (
            ("01", "Connect OBS", "Link your local OBS to switch scenes and mix audio.", "Settings"),
            ("02", "Add your friends", "Enter each SRT read link and token from your server admin.", "Stream Sources"),
            ("03", "Go live together", "Capture your PC, webcam and mic, then publish your stream.", "Go Live"),
        )
        for column, (number, title, description, destination) in enumerate(steps):
            step = QFrame()
            step.setObjectName("stepCard")
            step_layout = QVBoxLayout(step)
            step_layout.setContentsMargins(15, 14, 15, 14)
            number_label = QLabel(number)
            number_label.setObjectName("stepNumber")
            title_label = QLabel(title)
            title_label.setObjectName("stepTitle")
            description_label = QLabel(description)
            description_label.setObjectName("muted")
            description_label.setWordWrap(True)
            action = QPushButton("Open")
            action.setObjectName("stepButton")
            action.clicked.connect(
                lambda checked=False, page_name=destination: self.navigate(page_name)
            )
            step_layout.addWidget(number_label)
            step_layout.addWidget(title_label)
            step_layout.addWidget(description_label, 1)
            step_layout.addWidget(action, 0, Qt.AlignmentFlag.AlignLeft)
            steps_grid.addWidget(step, 0, column)
        steps_layout.addLayout(steps_grid)
        layout.addWidget(steps_panel)

        controls, controls_layout = panel("Production Controls")
        row = QHBoxLayout()
        self.start_button = QPushButton("Start Stream")
        self.start_button.setObjectName("successButton")
        self.start_button.setToolTip("Start the stream through the connected OBS instance")
        self.start_button.clicked.connect(self.start_production)
        self.stop_button = QPushButton("Stop Stream")
        self.stop_button.setObjectName("dangerButton")
        self.stop_button.setToolTip("Stop the active OBS stream")
        self.stop_button.clicked.connect(self.stop_production)
        self.auto_button = QPushButton("Automatic Director")
        self.auto_button.setCheckable(True)
        self.auto_button.setEnabled(False)
        self.auto_button.setToolTip("Configure director_rules in config.json and connect OBS")
        self.auto_button.toggled.connect(self._toggle_auto_director)
        self.manual_override_button = QPushButton("Manual Override")
        self.manual_override_button.setCheckable(True)
        self.manual_override_button.setChecked(True)
        self.manual_override_button.toggled.connect(self._toggle_manual_override)
        self.manual_mode = StatusPill("MANUAL CONTROL ACTIVE")
        self.manual_mode.setObjectName("smallPill")
        row.addWidget(self.start_button)
        row.addWidget(self.stop_button)
        row.addWidget(self.auto_button)
        row.addWidget(self.manual_override_button)
        row.addWidget(self.manual_mode)
        row.addStretch()
        controls_layout.addLayout(row)
        layout.addWidget(controls)

        creator_frame, creator_layout = panel("Creator SRT Feeds")
        grid = QGridLayout()
        self.creator_cards: list[CreatorCard] = []
        self.audio_channels: list[AudioChannel] = []
        for index, creator in enumerate(self.config.creators):
            card = CreatorCard(creator)
            card.select_requested.connect(self.select_creator)
            card.source_enabled_requested.connect(self.set_creator_source)
            self.creator_cards.append(card)
            grid.addWidget(card, index // 2, index % 2)
        creator_layout.addLayout(grid)
        layout.addWidget(creator_frame)

        bottom = QHBoxLayout()
        preview_panel, preview_layout = panel("OBS Program Preview")
        self.program_preview = QLabel("Connect to local OBS to display its program output")
        self.program_preview.setObjectName("programPreview")
        self.program_preview.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self.program_preview.setMinimumSize(420, 236)
        self.program_preview.setScaledContents(False)
        preview_layout.addWidget(self.program_preview)
        status_panel, status_layout = panel("Production Status")
        self.scene_status = QLabel("Active scene: —")
        self.duration_status = QLabel("Stream duration: 00:00:00")
        self.recording_status = QLabel("Recording: inactive")
        self.connection_status = QLabel("OBS not connected")
        for label in (
            self.scene_status,
            self.duration_status,
            self.recording_status,
            self.connection_status,
        ):
            status_layout.addWidget(label)
        bottom.addWidget(preview_panel, 3)
        bottom.addWidget(status_panel, 1)
        layout.addLayout(bottom)

        timeline_panel, timeline_layout = panel("Event Timeline")
        self.timeline = Timeline()
        timeline_layout.addWidget(self.timeline)
        layout.addWidget(timeline_panel)
        layout.addStretch()
        return page

    def create_live_production(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(18, 18, 18, 18)
        heading = QLabel("Live Production")
        heading.setObjectName("pageTitle")
        layout.addWidget(heading)
        controls, controls_layout = panel("Program Control")
        row = QHBoxLayout()
        self.live_scene_combo = QComboBox()
        self.live_scene_combo.setMinimumWidth(220)
        self.layout_combo = QComboBox()
        self.layout_combo.setMinimumWidth(200)
        self.layout_combo.addItem("Configured scene layouts", "")
        for name, scene_name in self.config.layouts.items():
            self.layout_combo.addItem(name, scene_name)
        self.layout_combo.currentIndexChanged.connect(self._apply_layout)
        switch = QPushButton("Switch Scene")
        switch.clicked.connect(self._switch_live_scene)
        row.addWidget(QLabel("Program scene"))
        row.addWidget(self.live_scene_combo)
        row.addWidget(switch)
        row.addSpacing(20)
        row.addWidget(QLabel("Layout"))
        row.addWidget(self.layout_combo)
        row.addStretch()
        controls_layout.addLayout(row)
        layout.addWidget(controls)

        preview_panel, preview_layout = panel("OBS Program Output")
        self.live_preview = QLabel("Connect to local OBS to view the program output")
        self.live_preview.setObjectName("programPreview")
        self.live_preview.setMinimumSize(640, 360)
        self.live_preview.setAlignment(Qt.AlignmentFlag.AlignCenter)
        preview_layout.addWidget(self.live_preview)
        layout.addWidget(preview_panel)
        layout.addStretch()
        return page

    def create_go_live(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(22, 20, 22, 24)
        layout.setSpacing(14)
        heading = QLabel("Go Live")
        heading.setObjectName("pageTitle")
        layout.addWidget(heading)
        subtitle = QLabel(
            "Share your screen, webcam and microphone with your production. "
            "Your publish token is saved securely on this PC."
        )
        subtitle.setObjectName("pageSubtitle")
        subtitle.setWordWrap(True)
        layout.addWidget(subtitle)

        connection_panel, connection_layout = panel("1  ·  Server")
        connection_fields = QGridLayout()
        connection_fields.setVerticalSpacing(10)
        self.publish_host = QLineEdit("srt.vortexdq.com")
        self.publish_host.setEchoMode(QLineEdit.EchoMode.Password)
        self.publish_host.setPlaceholderText("srt.vortexdq.com")
        self.publish_port = QLineEdit("8890")
        self.publish_port.setMaximumWidth(130)
        for row, (label, field) in enumerate((
            ("Media server", self.publish_host),
            ("SRT port", self.publish_port),
        )):
            connection_fields.addWidget(QLabel(label), row, 0)
            connection_fields.addWidget(field, row, 1)
        connection_layout.addLayout(connection_fields)
        connection_help = QLabel("Use the DNS-only media hostname from your server administrator.")
        connection_help.setObjectName("muted")
        connection_help.setWordWrap(True)
        connection_layout.addWidget(connection_help)

        stream_panel, stream_layout = panel("2  ·  Stream access")
        stream_fields = QGridLayout()
        stream_fields.setVerticalSpacing(10)
        self.publish_stream_name = QLineEdit()
        self.publish_stream_name.setPlaceholderText("show42-alice")
        self.publish_token = QLineEdit()
        self.publish_token.setEchoMode(QLineEdit.EchoMode.Password)
        self.publish_token.setPlaceholderText("Paste a publish-only token")
        for row, (label, field) in enumerate((
            ("Stream name", self.publish_stream_name),
            ("Publish token", self.publish_token),
        )):
            stream_fields.addWidget(QLabel(label), row, 0)
            stream_fields.addWidget(field, row, 1)
        stream_layout.addLayout(stream_fields)
        stream_help = QLabel("Use a unique stream name for each creator, for example show42-alice.")
        stream_help.setObjectName("muted")
        stream_help.setWordWrap(True)
        stream_layout.addWidget(stream_help)

        layout.addWidget(connection_panel)
        layout.addWidget(stream_panel)

        capture_panel, capture_layout = panel("3  ·  What viewers see")
        capture_fields = QGridLayout()
        capture_fields.setVerticalSpacing(10)
        self.capture_target = QLineEdit("desktop")
        self.capture_target.setPlaceholderText("desktop, or the exact title of your game window")
        self.webcam_device = QComboBox()
        self.webcam_device.setEditable(True)
        self.webcam_device.setPlaceholderText("Choose a webcam")
        self.microphone_device = QComboBox()
        self.microphone_device.setEditable(True)
        self.microphone_device.setPlaceholderText("Choose a microphone")
        for row, (label, field) in enumerate((
            ("Desktop or game window", self.capture_target),
            ("Webcam", self.webcam_device),
            ("Microphone", self.microphone_device),
        )):
            capture_fields.addWidget(QLabel(label), row, 0)
            capture_fields.addWidget(field, row, 1)
        capture_layout.addLayout(capture_fields)
        device_row = QHBoxLayout()
        self.refresh_devices_button = QPushButton("Find cameras and microphones")
        self.refresh_devices_button.clicked.connect(self._refresh_publish_devices)
        device_row.addWidget(self.refresh_devices_button)
        capture_format = QLabel("720p · 30 fps · H.264 video · AAC microphone audio")
        capture_format.setObjectName("muted")
        capture_format.setWordWrap(True)
        device_row.addWidget(capture_format)
        device_row.addStretch()
        capture_layout.addLayout(device_row)
        layout.addWidget(capture_panel)

        note_frame = QFrame()
        note_frame.setObjectName("warningPanel")
        note_layout = QHBoxLayout(note_frame)
        note_layout.setContentsMargins(14, 11, 14, 11)
        note = QLabel(
            "Security reminder: Windows process-inspection tools may show the publish token "
            "while you are live. Use a short-lived, publish-only token and revoke it after testing."
        )
        note.setObjectName("warningText")
        note.setWordWrap(True)
        note_layout.addWidget(note)
        layout.addWidget(note_frame)

        controls = QHBoxLayout()
        self.media_publish_status = StatusPill("Publisher stopped")
        self.media_publish_status.setObjectName("smallPill")
        self.start_publish_button = QPushButton("Go live")
        self.start_publish_button.setObjectName("successButton")
        self.start_publish_button.clicked.connect(self.start_media_publish)
        self.stop_publish_button = QPushButton("End broadcast")
        self.stop_publish_button.setObjectName("dangerButton")
        self.stop_publish_button.setEnabled(False)
        self.stop_publish_button.clicked.connect(self.stop_media_publish)
        controls.addWidget(self.media_publish_status)
        controls.addStretch()
        controls.addWidget(self.start_publish_button)
        controls.addWidget(self.stop_publish_button)
        layout.addLayout(controls)
        layout.addStretch()
        return page

    def create_sources(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(22, 20, 22, 24)
        layout.setSpacing(12)
        heading = QLabel("Stream Sources")
        heading.setObjectName("pageTitle")
        layout.addWidget(heading)
        subtitle = QLabel(
            "Bring your friends' broadcasts into the control room. Each person needs "
            "their own stream name and a publish token from your server admin."
        )
        subtitle.setObjectName("pageSubtitle")
        subtitle.setWordWrap(True)
        layout.addWidget(subtitle)
        info_frame = QFrame()
        info_frame.setObjectName("infoBanner")
        info_layout = QVBoxLayout(info_frame)
        info_layout.setContentsMargins(14, 11, 14, 11)
        info = QLabel(
            "Paste a read URL without its token, then paste the read token in the secret box. "
            "Tokens are kept in Windows Credential Manager. A prefix-scoped read token can be "
            "shared across feeds only when the server admin has enabled that access."
        )
        info.setObjectName("infoText")
        info.setWordWrap(True)
        info_layout.addWidget(info)
        layout.addWidget(info_frame)
        for index, creator in enumerate(self.config.creators):
            frame, frame_layout = panel(creator.name)
            row = QHBoxLayout()
            url = QLineEdit(creator.srt_url)
            url.setPlaceholderText(
                "srt://server:8890?mode=caller&streamid=read:show42-alice:any"
            )
            url.setObjectName(f"srtUrl{index}")
            secret = QLineEdit()
            secret.setEchoMode(QLineEdit.EchoMode.Password)
            secret.setPlaceholderText("Read token or legacy SRT passphrase")
            secret.setMinimumWidth(210)
            apply = QPushButton("Save & connect")
            apply.setObjectName("successButton")
            apply.clicked.connect(
                lambda checked=False, feed_index=index, field=url, secret=secret: self._configure_feed_fields(
                    feed_index, field, secret
                )
            )
            row.addWidget(url, 1)
            row.addWidget(secret)
            row.addWidget(apply)
            frame_layout.addLayout(row)
            details = QLabel(
                f"OBS source: {creator.source_name} · Output: {creator.width}×"
                f"{creator.height} at {creator.fps} fps · read tokens may be reused across feeds"
            )
            details.setObjectName("muted")
            details.setWordWrap(True)
            frame_layout.addWidget(details)
            layout.addWidget(frame)
        layout.addStretch()
        return page

    def _configure_feed_fields(
        self,
        index: int,
        url_field: QLineEdit,
        secret_field: QLineEdit,
    ) -> None:
        url = url_field.text()
        secret = secret_field.text()
        secret_field.clear()
        self.configure_feed(index, url, secret)

    def _refresh_publish_devices(self) -> None:
        self._submit(
            "Capture device discovery",
            list_dshow_devices,
            self._publish_devices_loaded,
        )

    def _publish_devices_loaded(self, devices: dict[str, list[str]]) -> None:
        for combo, names in (
            (self.webcam_device, devices["video"]),
            (self.microphone_device, devices["audio"]),
        ):
            current = combo.currentText()
            combo.clear()
            combo.addItems(names)
            if current and current not in names:
                combo.setEditText(current)
        self.record_event(
            f"Found {len(devices['video'])} webcam(s) and "
            f"{len(devices['audio'])} microphone(s)"
        )

    def start_media_publish(self) -> None:
        if self.media_publisher and self.media_publisher.isRunning():
            self.record_event("A broadcast is already running", category="warning")
            return
        token = self.publish_token.text().strip()
        try:
            host = self.publish_host.text().strip()
            port = int(self.publish_port.text().strip())
            stream_name = self.publish_stream_name.text().strip()
            account = build_publish_credential_account(host, port, stream_name)
            legacy_account = f"{host}:{port}:{stream_name}"
            if not token:
                token = get_credential(
                    MEDIA_PUBLISH_TOKEN_SERVICE,
                    account,
                ) or get_credential(MEDIA_PUBLISH_TOKEN_SERVICE, legacy_account) or ""
                if token:
                    set_credential(MEDIA_PUBLISH_TOKEN_SERVICE, account, token)
                    delete_credential(MEDIA_PUBLISH_TOKEN_SERVICE, legacy_account)
            if not token:
                self.record_event("Enter a MediaMTX publish token", category="error")
                return
            config = MediaPublisherConfig(
                host=host,
                port=port,
                stream_name=stream_name,
                token=token,
                capture_target=self.capture_target.text(),
                webcam_device=self.webcam_device.currentText(),
                microphone_device=self.microphone_device.currentText(),
            )
        except (ValueError, RuntimeError) as exc:
            self.record_event(
                f"Broadcast settings rejected: {self._safe_error(exc)}",
                category="error",
            )
            return
        if self.publish_token.text().strip():
            try:
                set_credential(MEDIA_PUBLISH_TOKEN_SERVICE, account, token)
                delete_credential(
                    MEDIA_PUBLISH_TOKEN_SERVICE,
                    f"{host}:{port}:{stream_name}",
                )
            except RuntimeError as exc:
                self.record_event(
                    f"Unable to store publish token: {self._safe_error(exc)}",
                    category="error",
                )
                return
        self._sensitive_values.add(token)
        self.publish_host.clear()
        self.publish_token.clear()
        self.media_publisher = MediaPublisherWorker(config)
        self.media_publisher.state_changed.connect(self._media_publish_state)
        self.media_publisher.finished.connect(self._media_publish_finished)
        self.start_publish_button.setEnabled(False)
        self.stop_publish_button.setEnabled(True)
        self.media_publisher.start()
        self.record_event(f"Starting broadcast for {stream_name}")

    def stop_media_publish(self) -> None:
        worker = self.media_publisher
        if not worker or not worker.isRunning():
            return
        self.stop_publish_button.setEnabled(False)
        try:
            worker.stop()
        except RuntimeError as exc:
            self.record_event(
                f"Unable to stop broadcast cleanly: {self._safe_error(exc)}",
                category="error",
            )

    @Slot(str, str)
    def _media_publish_state(self, state: str, detail: str) -> None:
        self.media_publish_status.setText(
            {
                "connecting": "Connecting to MediaMTX",
                "publishing": "Sending media",
                "reconnecting": "Reconnecting",
                "disconnected": "Publisher stopped",
                "error": "Publisher error",
            }.get(state, detail)
        )
        if state in {"error", "reconnecting", "publishing"}:
            self.record_event(f"Broadcast: {detail}", category=state)
        if state == "disconnected":
            self._media_publish_finished()

    @Slot()
    def _media_publish_finished(self) -> None:
        self.start_publish_button.setEnabled(True)
        self.stop_publish_button.setEnabled(False)

    def create_scenes(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(18, 18, 18, 18)
        heading = QLabel("Scene Manager")
        heading.setObjectName("pageTitle")
        layout.addWidget(heading)
        frame, frame_layout = panel("OBS Scenes")
        row = QHBoxLayout()
        self.scene_combo = QComboBox()
        switch = QPushButton("Switch Scene")
        switch.clicked.connect(self.switch_scene)
        row.addWidget(self.scene_combo, 1)
        row.addWidget(switch)
        frame_layout.addLayout(row)
        layout.addWidget(frame)
        layout.addStretch()
        return page

    def create_audio(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(18, 18, 18, 18)
        heading = QLabel("Audio Mixer")
        heading.setObjectName("pageTitle")
        layout.addWidget(heading)
        frame, frame_layout = panel("Creator OBS Audio Inputs")
        self.audio_channels: list[AudioChannel] = []
        for creator in self.config.creators:
            channel = AudioChannel(creator.name, creator.audio_source)
            channel.mute_requested.connect(self.set_creator_mute)
            channel.volume_requested.connect(self.set_creator_volume)
            channel.set_enabled(False)
            self.audio_channels.append(channel)
            frame_layout.addWidget(channel)
        note = QLabel("Audio activity metering is unavailable for these configured OBS inputs.")
        note.setObjectName("muted")
        frame_layout.addWidget(note)
        layout.addWidget(frame)
        layout.addStretch()
        return page

    def create_creators(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(18, 18, 18, 18)
        heading = QLabel("Creator Management")
        heading.setObjectName("pageTitle")
        layout.addWidget(heading)
        frame, frame_layout = panel("Configured Creator Feeds")
        for creator in self.config.creators:
            item = QLabel(
                f"{creator.name} · OBS source: {creator.source_name} · Audio: "
                f"{creator.audio_source} · Output {creator.width}×{creator.height} "
                f"@ {creator.fps} fps (configured)"
            )
            item.setWordWrap(True)
            frame_layout.addWidget(item)
        layout.addWidget(frame)
        layout.addStretch()
        return page

    def create_recording(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(18, 18, 18, 18)
        heading = QLabel("Recording")
        heading.setObjectName("pageTitle")
        layout.addWidget(heading)
        frame, frame_layout = panel("OBS Recording")
        row = QHBoxLayout()
        start = QPushButton("Start Recording")
        stop = QPushButton("Stop Recording")
        start.clicked.connect(self.start_recording)
        stop.clicked.connect(self.stop_recording)
        row.addWidget(start)
        row.addWidget(stop)
        row.addStretch()
        frame_layout.addLayout(row)
        layout.addWidget(frame)
        layout.addStretch()
        return page

    def create_analytics(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(18, 18, 18, 18)
        heading = QLabel("Analytics")
        heading.setObjectName("pageTitle")
        layout.addWidget(heading)
        frame, frame_layout = panel("Feed Diagnostics")
        info = QLabel(
            "Measured decoded frame rate and source metadata appear on each feed card. "
            "Input bitrate, SRT latency, and dropped-frame counts are shown as unavailable "
            "unless the media source reports them."
        )
        info.setWordWrap(True)
        info.setObjectName("muted")
        frame_layout.addWidget(info)
        layout.addWidget(frame)
        layout.addStretch()
        return page

    def create_settings(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(18, 18, 18, 18)
        heading = QLabel("Settings")
        heading.setObjectName("pageTitle")
        layout.addWidget(heading)
        frame, frame_layout = panel("Local OBS WebSocket")
        self.obs_host = QLineEdit(self.config.obs.host)
        self.obs_port = QLineEdit(str(self.config.obs.port))
        self.obs_password = QLineEdit()
        self.obs_password.setEchoMode(QLineEdit.EchoMode.Password)
        self.obs_password.setPlaceholderText("Leave blank to use saved Windows credential")
        for label, field in (
            ("Host (loopback only)", self.obs_host),
            ("Port", self.obs_port),
            ("Password", self.obs_password),
        ):
            frame_layout.addWidget(QLabel(label))
            frame_layout.addWidget(field)
        row = QHBoxLayout()
        connect = QPushButton("Connect")
        disconnect = QPushButton("Disconnect")
        connect.clicked.connect(self.connect_obs)
        disconnect.clicked.connect(self.disconnect_obs)
        row.addWidget(connect)
        row.addWidget(disconnect)
        row.addStretch()
        frame_layout.addLayout(row)
        layout.addWidget(frame)
        security_note = QLabel(
            "OBS management is restricted to localhost. A supplied password is stored "
            "in Windows Credential Manager and is never written to the project config."
        )
        security_note.setObjectName("muted")
        security_note.setWordWrap(True)
        layout.addWidget(security_note)
        layout.addStretch()
        return page

    def create_remote_sessions(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(18, 18, 18, 18)
        heading = QLabel("Remote Sessions")
        heading.setObjectName("pageTitle")
        layout.addWidget(heading)

        relay_panel, relay_layout = panel("Outbound Relay Control Plane")
        relay_row = QHBoxLayout()
        self.remote_relay_status = StatusPill("Relay disconnected")
        self.remote_relay_status.setObjectName("smallPill")
        self.remote_relay_button = QPushButton("Connect to Relay")
        self.remote_relay_button.clicked.connect(self._toggle_relay_connection)
        self.remote_peers_button = QPushButton("Refresh peers")
        self.remote_peers_button.clicked.connect(self._request_relay_peers)
        self.remote_peers_button.setEnabled(False)
        relay_row.addWidget(self.remote_relay_status)
        relay_row.addWidget(self.remote_relay_button)
        relay_row.addWidget(self.remote_peers_button)
        relay_row.addStretch()
        relay_layout.addLayout(relay_row)
        remote_config = self.config.settings.remote_sessions
        self.remote_relay_identity = QLabel(
            f"Endpoint: {os.getenv('VORTEXDQ_RELAY_URL') or remote_config.relay_endpoint} · "
            f"Client ID: {os.getenv('VORTEXDQ_CLIENT_ID') or remote_config.client_id or 'from token'} · "
            f"Target: {os.getenv('VORTEXDQ_TARGET_CLIENT_ID') or remote_config.target_client_id or 'room'}"
        )
        self.remote_relay_identity.setObjectName("muted")
        self.remote_relay_identity.setWordWrap(True)
        relay_layout.addWidget(self.remote_relay_identity)
        layout.addWidget(relay_panel)

        peers_panel, peers_layout = panel("Relay Room Peers")
        self.remote_peers_table = QTableWidget(0, 2)
        self.remote_peers_table.setHorizontalHeaderLabels(["Client ID", "State"])
        self.remote_peers_table.setEditTriggers(QTableWidget.EditTrigger.NoEditTriggers)
        self.remote_peers_table.horizontalHeader().setStretchLastSection(True)
        peers_layout.addWidget(self.remote_peers_table)
        layout.addWidget(peers_panel)

        note = QLabel(
            "All remote control traffic is JSON over an outbound WSS connection to "
            "status.vortexdq.com. No host control or media listener is opened, and "
            "OBS WebSocket remains loopback-only. SRT media credentials and the "
            "central media gateway are not deployed yet; remote video is unavailable "
            "until that gateway is active."
        )
        note.setObjectName("muted")
        note.setWordWrap(True)
        layout.addWidget(note)
        layout.addStretch()
        return page

    def _toggle_relay_connection(self) -> None:
        if self.relay_client and self.relay_client.isRunning():
            self.relay_client.stop(send_leave=True)
            self.remote_relay_status.set_status("Disconnecting from relay", "warning")
            self.remote_relay_button.setText("Disconnecting...")
            self.remote_relay_button.setEnabled(False)
            return

        remote = self.config.settings.remote_sessions
        endpoint = os.getenv("VORTEXDQ_RELAY_URL") or remote.relay_endpoint
        client_id = (os.getenv("VORTEXDQ_CLIENT_ID") or remote.client_id).strip()
        self._relay_target = (
            os.getenv("VORTEXDQ_TARGET_CLIENT_ID") or remote.target_client_id or ""
        ).strip()
        try:
            if not client_id:
                raise RelayClientError(
                    "Set VORTEXDQ_CLIENT_ID or remote_sessions.client_id"
                )
            validate_relay_client_id(client_id)
            if self._relay_target:
                self._relay_target = validate_relay_client_id(
                    self._relay_target.strip(),
                    "target_client_id",
                )
            if not get_relay_token(client_id):
                raise RelayClientError(
                    "Set VORTEXDQ_RELAY_TOKEN or provision a token in Windows Credential Manager"
                )
            client = RelayClient(
                endpoint,
                client_id,
                lambda: get_relay_token(client_id),
                parent=self,
            )
        except (RelayClientError, RuntimeError) as exc:
            self.record_event(f"Relay connection could not start: {exc}", category="error")
            self.remote_relay_status.set_status("Relay configuration error", "error")
            return

        client.status_changed.connect(self._relay_status_changed)
        client.welcome_received.connect(self._relay_welcome_received)
        client.message_received.connect(self._relay_message_received)
        client.finished.connect(self._relay_client_finished)
        self.relay_client = client
        self.remote_relay_status.set_status("Connecting to relay", "warning")
        self.remote_relay_button.setText("Disconnect")
        self.remote_relay_button.setEnabled(True)
        client.start()

    @Slot()
    def _relay_client_finished(self) -> None:
        client = self.sender()
        if not isinstance(client, RelayClient):
            return
        if self.relay_client is client:
            self.relay_client = None
        if hasattr(self, "remote_relay_button"):
            self.remote_relay_button.setText("Connect to Relay")
            self.remote_relay_button.setEnabled(True)

    @Slot(str, str)
    def _relay_status_changed(self, state: str, detail: str) -> None:
        styles = {
            "connected": "good",
            "connecting": "warning",
            "refreshing": "warning",
            "reconnecting": "warning",
            "error": "error",
            "disconnected": "neutral",
        }
        self.remote_relay_status.set_status(detail, styles.get(state, "neutral"))
        self.remote_peers_button.setEnabled(state == "connected")
        if state == "disconnected":
            self.remote_relay_button.setText("Connect to Relay")
            self.remote_relay_button.setEnabled(True)
        if state in {"error", "reconnecting"}:
            self.record_event(detail, category="warning" if state == "reconnecting" else "error")

    @Slot(object)
    def _relay_welcome_received(self, message: dict[str, Any]) -> None:
        room = str(message["room"])
        cid = str(message["cid"])
        self._relay_room = room
        self.record_event(
            f"Relay authenticated client {cid} in room {room}",
            category="production",
        )
        if self.relay_client:
            self.relay_client.send_control(
                {"event": "ready", "role": "studio", "name": self.config.workspace},
                target=self._relay_target or "room",
            )
            self.relay_client.request_peers()

    @Slot(object)
    def _relay_message_received(self, message: dict[str, Any]) -> None:
        message_type = message.get("type")
        if message_type == "peers":
            peers = message.get("peers")
            if isinstance(peers, list) and all(isinstance(peer, str) for peer in peers):
                self._relay_peers = peers
                self.remote_peers_table.setRowCount(len(peers))
                for row, peer in enumerate(peers):
                    self.remote_peers_table.setItem(row, 0, QTableWidgetItem(peer))
                    self.remote_peers_table.setItem(row, 1, QTableWidgetItem("In room"))
            return
        if message_type == "ack":
            if message.get("delivered") == 0:
                self.record_event(
                    f"Relay message was not delivered ({message.get('code', 'no_target')})",
                    category="warning",
                )
            return
        if message_type == "error":
            self.record_event(
                f"Relay returned error: {message.get('code', 'unknown')}",
                category="error",
            )
            return
        sender = message.get("from")
        data = message.get("data")
        event = data.get("event") if isinstance(data, dict) else None
        detail = f"Received relay {message_type} from {sender or 'unknown client'}"
        if isinstance(event, str):
            detail += f" ({event})"
        self.record_event(detail, category="production")

    def _request_relay_peers(self) -> None:
        if self.relay_client and self.relay_client.isRunning():
            self.relay_client.request_peers()

    def navigate(self, name: str) -> None:
        if name not in self.PAGE_NAMES:
            return
        for button_name, button in self.nav_buttons.items():
            button.setChecked(button_name == name)
        self.pages.setCurrentIndex(self.PAGE_NAMES.index(name))

    def _toggle_remote_gateway(self) -> None:
        if self.remote_gateway is not None:
            try:
                self.remote_gateway.stop()
            except RuntimeError as exc:
                self.record_event(f"Remote gateway shutdown failed: {exc}", category="error")
                return
            self.remote_gateway = None
            self.record_event("Remote creator gateway stopped", category="production")
            self._refresh_remote_ui()
            return
        gateway = RemoteGateway(
            self.config.settings.remote_sessions,
            self.remote_sessions,
        )
        try:
            gateway.start()
        except RuntimeError as exc:
            self.record_event(f"Remote gateway could not start: {exc}", category="error")
            return
        self.remote_gateway = gateway
        self.record_event("Remote creator gateway started", category="production")
        self._refresh_remote_ui()

    def _create_remote_session(self) -> None:
        try:
            session = self.remote_sessions.create_session(self.remote_session_limit.value())
        except RemoteSessionError as exc:
            self.record_event(f"Remote session creation failed: {exc}", category="error")
            return
        self.remote_invitation_code.clear()
        self.record_event(
            f"Remote production session {session['id']} created "
            f"(limit {session['max_creators']})",
            category="production",
        )
        self._refresh_remote_ui()

    def _end_remote_session(self) -> None:
        session = self.remote_sessions.active_session()
        if not session:
            return
        for participant_id in list(self.remote_workers):
            try:
                self._stop_remote_worker(participant_id)
            except RuntimeError as exc:
                self.record_event(
                    f"Remote feed did not stop cleanly: {exc}",
                    category="error",
                )
        try:
            self.remote_sessions.end_session(str(session["id"]))
        except (RemoteSessionError, RuntimeError) as exc:
            self.record_event(f"Unable to end remote session: {exc}", category="error")
            return
        self.remote_invitation_code.clear()
        self.record_event("Remote production session ended", category="production")
        self._refresh_remote_ui()

    def _create_remote_invitation(self) -> None:
        session = self.remote_sessions.active_session()
        if not session:
            return
        if not self.remote_gateway:
            self.record_event("Start the remote gateway before creating invitations", category="warning")
            return
        if not self.remote_gateway.is_remote_reachable():
            self.record_event(
                "The control gateway is bound to loopback; configure a public TLS endpoint",
                category="error",
            )
            return
        remote = self.config.settings.remote_sessions
        if not remote.media_public_host:
            self.record_event(
                "Set remote_sessions.media_public_host before inviting creators",
                category="error",
            )
            return
        try:
            invitation = self.remote_sessions.create_invitation(
                str(session["id"]),
                self.remote_invitation_expiry.value(),
            )
        except RemoteSessionError as exc:
            self.record_event(f"Invitation could not be created: {exc}", category="error")
            return
        self.remote_invitation_code.setText(str(invitation["code"]))
        self.record_event(
            f"Creator invitation {invitation['id']} created; expires at "
            f"{str(invitation['expires_at'])[:19]} UTC",
            category="production",
        )
        self._refresh_remote_ui()

    def _revoke_remote_invitation(self, invitation_id: str) -> None:
        session = self.remote_sessions.active_session()
        if not session:
            return
        try:
            self.remote_sessions.revoke_invitation(str(session["id"]), invitation_id)
        except RemoteSessionError as exc:
            self.record_event(f"Invitation could not be revoked: {exc}", category="error")
            return
        if self.remote_invitation_code.text().startswith(f"{invitation_id}."):
            self.remote_invitation_code.clear()
        self.record_event(f"Invitation {invitation_id} revoked", category="production")
        self._refresh_remote_ui()

    def _refresh_remote_ui(self) -> None:
        if not hasattr(self, "remote_gateway_status"):
            return
        if self.remote_gateway:
            self.remote_gateway_status.set_status("Gateway online", "good")
            self.remote_gateway_button.setText("Stop Remote Gateway")
            self.remote_gateway_address.setText(self.remote_gateway.status())
        else:
            self.remote_gateway_status.set_status("Gateway stopped", "neutral")
            self.remote_gateway_button.setText("Start Remote Gateway")
            self.remote_gateway_address.setText(
                "Set TLS certificate/key, public_control_host and media_public_host "
                "in config.json before starting remote access."
            )
        session = self.remote_sessions.active_session()
        if not session:
            self.remote_session_status.setText("No active remote session")
            self.remote_create_session_button.setEnabled(True)
            self.remote_end_session_button.setEnabled(False)
            self.remote_create_invitation_button.setEnabled(False)
            self.remote_invitation_table.setRowCount(0)
            self.remote_participant_table.setRowCount(0)
            self._remote_rendered_ids = []
            self.remote_previews.clear()
            self._remote_invitation_signature = ()
            return
        session_id = str(session["id"])
        participants = self.remote_sessions.list_participants(session_id)
        pending_count = sum(item.state == "pending" for item in participants)
        connected_count = sum(item.state == "connected" for item in participants)
        self.remote_session_status.setText(
            f"Session {session_id} · Active · {pending_count} pending · "
            f"{connected_count} connected · limit {session['max_creators']}"
        )
        self.remote_create_session_button.setEnabled(False)
        self.remote_end_session_button.setEnabled(True)
        self.remote_create_invitation_button.setEnabled(
            self.remote_gateway is not None
            and self.remote_gateway.is_remote_reachable()
            and bool(self.config.settings.remote_sessions.media_public_host)
        )
        invitations = self.remote_sessions.list_invitations(session_id)
        invitation_signature = tuple(
            (str(item["id"]), str(item["expires_at"]), str(item["state"]))
            for item in invitations
        )
        if invitation_signature != self._remote_invitation_signature:
            self.remote_invitation_table.setRowCount(len(invitations))
            for row, item in enumerate(invitations):
                self.remote_invitation_table.setItem(
                    row, 0, QTableWidgetItem(str(item["id"]))
                )
                self.remote_invitation_table.setItem(
                    row, 1, QTableWidgetItem(str(item["expires_at"])[:19] + " UTC")
                )
                self.remote_invitation_table.setItem(
                    row, 2, QTableWidgetItem(str(item["state"]).title())
                )
                button = QPushButton("Revoke")
                button.setEnabled(item["state"] == "issued")
                button.clicked.connect(
                    lambda checked=False, invite_id=str(item["id"]):
                    self._revoke_remote_invitation(invite_id)
                )
                self.remote_invitation_table.setCellWidget(row, 3, button)
            self._remote_invitation_signature = invitation_signature
        ids = [item.participant_id for item in participants]
        if ids != self._remote_rendered_ids:
            self.remote_participant_table.setRowCount(len(participants))
            self.remote_previews = {}
            for row, participant in enumerate(participants):
                self.remote_participant_table.setItem(
                    row, 0, QTableWidgetItem(participant.name)
                )
                preview = VideoSurface(
                    "Waiting for approved SRT feed"
                    if participant.state == "pending"
                    else "Waiting for first decoded frame"
                )
                preview.setMinimumSize(180, 102)
                self.remote_previews[participant.participant_id] = preview
                self.remote_participant_table.setCellWidget(row, 1, preview)
                source_combo = QComboBox()
                source_combo.addItem("Select OBS input", "")
                for source in dict.fromkeys(
                    creator.source_name for creator in self.config.creators
                ):
                    source_combo.addItem(source, source)
                self.remote_participant_table.setCellWidget(row, 4, source_combo)
                actions = QWidget()
                action_layout = QHBoxLayout(actions)
                action_layout.setContentsMargins(2, 2, 2, 2)
                approve = QPushButton("Approve")
                approve.clicked.connect(
                    lambda checked=False, pid=participant.participant_id:
                    self._approve_remote_participant(pid)
                )
                reject = QPushButton("Reject")
                reject.clicked.connect(
                    lambda checked=False, pid=participant.participant_id:
                    self._reject_remote_participant(pid)
                )
                reconnect = QPushButton("Reconnect")
                reconnect.clicked.connect(
                    lambda checked=False, pid=participant.participant_id:
                    self._reconnect_remote_participant(pid)
                )
                remove = QPushButton("Remove")
                remove.clicked.connect(
                    lambda checked=False, pid=participant.participant_id:
                    self._remove_remote_participant(pid)
                )
                assign = QPushButton("Assign")
                assign.clicked.connect(
                    lambda checked=False, pid=participant.participant_id,
                    combo=source_combo: self._assign_remote_source(pid, combo.currentData())
                )
                for button in (approve, reject, reconnect, remove, assign):
                    action_layout.addWidget(button)
                self.remote_participant_table.setCellWidget(row, 5, actions)
                self.remote_participant_table.setRowHeight(row, 112)
            self._remote_rendered_ids = ids
        for row, participant in enumerate(participants):
            self.remote_participant_table.setItem(
                row, 2, QTableWidgetItem(participant.state.title())
            )
            self.remote_participant_table.setItem(
                row,
                3,
                QTableWidgetItem(str(participant.media_port or "—")),
            )
            source_combo = self.remote_participant_table.cellWidget(row, 4)
            if isinstance(source_combo, QComboBox):
                source_combo.blockSignals(True)
                source_combo.setCurrentIndex(
                    max(0, source_combo.findData(participant.assigned_source))
                )
                source_combo.blockSignals(False)
            action_widget = self.remote_participant_table.cellWidget(row, 5)
            if action_widget:
                buttons = action_widget.findChildren(QPushButton)
                if len(buttons) == 5:
                    buttons[0].setVisible(participant.state == "pending")
                    buttons[1].setVisible(participant.state == "pending")
                    buttons[2].setVisible(
                        participant.state in {"disconnected", "reconnecting", "error"}
                    )
                    buttons[3].setVisible(
                        participant.state not in {"removed", "rejected", "ended"}
                    )
                    buttons[4].setVisible(
                        participant.media_port is not None
                        and participant.state not in {"removed", "rejected", "ended"}
                    )
                    buttons[4].setEnabled(self.obs.connected())
            if participant.state in {"removed", "rejected", "ended"}:
                preview = self.remote_previews.get(participant.participant_id)
                if preview:
                    preview.clear_frame(participant.state.title())

    def _approve_remote_participant(self, participant_id: str) -> None:
        participant = None
        try:
            participant = self.remote_sessions.approve_participant(participant_id)
            passphrase = self.remote_sessions.get_secret(
                REMOTE_MEDIA_CREDENTIAL_SERVICE, participant_id
            )
            if not passphrase:
                raise RuntimeError("Remote SRT credentials could not be loaded")
            self._sensitive_values.add(passphrase)
            self._start_remote_worker(participant, passphrase)
        except (RemoteSessionError, RuntimeError, ValidationError) as exc:
            if participant:
                self.remote_sessions.update_media_state(participant_id, "error")
            self.record_event(f"Creator approval failed: {self._safe_error(exc)}", category="error")
            self._refresh_remote_ui()
            return
        self.record_event(f"Approved remote creator {participant.name}", category="production")
        self._refresh_remote_ui()

    def _resume_remote_feeds(self) -> None:
        for participant in self._recovered_remote_participants:
            try:
                passphrase = self.remote_sessions.get_secret(
                    REMOTE_MEDIA_CREDENTIAL_SERVICE,
                    participant.participant_id,
                )
                if not passphrase:
                    raise RuntimeError("Remote SRT credentials are unavailable")
                if not self.config.settings.remote_sessions.media_public_host:
                    raise RuntimeError("Remote media public host is not configured")
                self._sensitive_values.add(passphrase)
                self._start_remote_worker(participant, passphrase)
            except (RuntimeError, ValidationError) as exc:
                self.remote_sessions.update_media_state(participant.participant_id, "error")
                self.record_event(
                    f"Unable to resume {participant.name}: {self._safe_error(exc)}",
                    category="error",
                )
        self._recovered_remote_participants = []

    def _reject_remote_participant(self, participant_id: str) -> None:
        try:
            participant = next(
                item for item in self.remote_sessions.list_participants(
                    str(self.remote_sessions.active_session()["id"])
                )
                if item.participant_id == participant_id
            )
            self.remote_sessions.reject_participant(participant_id)
        except (RemoteSessionError, StopIteration, TypeError) as exc:
            self.record_event(f"Creator request could not be rejected: {exc}", category="error")
            return
        self.record_event(f"Rejected remote creator {participant.name}", category="production")
        self._refresh_remote_ui()

    def _remove_remote_participant(self, participant_id: str) -> None:
        try:
            self._stop_remote_worker(participant_id)
        except RuntimeError as exc:
            self.record_event(f"Creator feed did not stop cleanly: {exc}", category="error")
            return
        try:
            self.remote_sessions.remove_participant(participant_id)
        except (RemoteSessionError, RuntimeError) as exc:
            self.record_event(f"Creator could not be removed: {exc}", category="error")
            return
        self.record_event("Remote creator removed from session", category="production")
        self._refresh_remote_ui()

    def _reconnect_remote_participant(self, participant_id: str) -> None:
        try:
            self._stop_remote_worker(participant_id)
            participant = self.remote_sessions.reconnect_participant(participant_id)
            passphrase = self.remote_sessions.get_secret(
                REMOTE_MEDIA_CREDENTIAL_SERVICE, participant_id
            )
            if not passphrase:
                raise RuntimeError("Remote SRT credentials could not be loaded")
            self._start_remote_worker(participant, passphrase)
        except (RemoteSessionError, RuntimeError, ValidationError) as exc:
            self.record_event(f"Creator reconnect failed: {self._safe_error(exc)}", category="error")
            return
        self.record_event(f"Reconnecting remote creator {participant.name}", category="production")
        self._refresh_remote_ui()

    def _assign_remote_source(self, participant_id: str, source_name: object) -> None:
        if not isinstance(source_name, str) or not source_name:
            self.record_event("Select an OBS media input first", category="warning")
            return
        if not self._require_obs():
            return
        session = self.remote_sessions.active_session()
        if not session:
            self.record_event("Remote production session is not active", category="error")
            return
        participant = next(
            (
                item
                for item in self.remote_sessions.list_participants(str(session["id"]))
                if item.participant_id == participant_id
            ),
            None,
        )
        if not participant or participant.local_output_port is None:
            self.record_event("Creator has no active local media relay", category="error")
            return
        relay_url = (
            f"udp://127.0.0.1:{participant.local_output_port}"
            "?fifo_size=1000000&overrun_nonfatal=1"
        )
        try:
            self.remote_sessions.validate_source_assignment(participant_id, source_name)
        except RemoteSessionError as exc:
            self.record_event(f"OBS input assignment rejected: {exc}", category="error")
            return
        if source_name in self._pending_remote_sources:
            self.record_event(
                "An OBS input assignment for that source is already in progress",
                category="warning",
            )
            return
        self._pending_remote_sources.add(source_name)

        def update_obs_source() -> None:
            try:
                self.obs.set_media_source_url(source_name, relay_url)
            except Exception:
                self._pending_remote_sources.discard(source_name)
                raise

        def assigned(_result: Any) -> None:
            self._pending_remote_sources.discard(source_name)
            try:
                self.remote_sessions.assign_source(participant_id, source_name)
            except RemoteSessionError as exc:
                self.record_event(f"OBS input assignment rejected: {exc}", category="error")
                return
            self.record_event(
                f"Assigned remote creator {participant.name} to OBS input {source_name}",
                category="production",
            )
            self._refresh_remote_ui()

        self._submit(
            "Assign remote OBS input",
            update_obs_source,
            assigned,
        )

    def _start_remote_worker(
        self,
        participant: RemoteParticipant,
        passphrase: str,
    ) -> None:
        raise RuntimeError(
            "Direct host SRT listeners are retired; media starts when relay media-auth is deployed"
        )

    def _remote_feed_state(
        self,
        participant_id: str,
        generation: int,
        state: str,
        detail: str,
    ) -> None:
        if (
            generation != self._remote_worker_generation.get(participant_id)
            or participant_id not in self.remote_workers
        ):
            return
        if state in {"connecting", "connected", "reconnecting", "disconnected", "error"}:
            self.remote_sessions.update_media_state(participant_id, state)
            participant = next(
                (
                    item
                    for session in [self.remote_sessions.active_session()]
                    if session
                    for item in self.remote_sessions.list_participants(str(session["id"]))
                    if item.participant_id == participant_id
                ),
                None,
            )
            if state in {"error", "reconnecting", "connected"}:
                self.record_event(
                    f"{participant.name if participant else 'Remote creator'}: {detail}",
                    category=state,
                )
            self._refresh_remote_ui()

    def _stop_remote_worker(self, participant_id: str) -> None:
        self._remote_worker_generation[participant_id] = (
            self._remote_worker_generation.get(participant_id, 0) + 1
        )
        worker = self.remote_workers.pop(participant_id, None)
        if worker:
            worker.stop()

    def _submit(
        self,
        name: str,
        operation: Callable[[], Any],
        callback: Callable[[Any], None] | None = None,
    ) -> int:
        task_id = self._next_task_id
        self._next_task_id += 1
        task = BackgroundTask(task_id, operation)
        task.signals.completed.connect(self._task_completed)
        self._pending_tasks[task_id] = (name, callback)
        self._task_pool.start(task)
        return task_id

    def _task_completed(self, task_id: int, result: Any, error: Exception | None) -> None:
        task = self._pending_tasks.pop(task_id, None)
        if task is None:
            return
        name, callback = task
        if name == "OBS status":
            self._poll_pending = False
        if error is not None:
            if name == "Automatic scene switch":
                self._director_pending_scene = None
            logger.warning(
                "background_operation_failed",
                operation=name,
                error_type=type(error).__name__,
            )
            self.record_event(f"{name} failed: {self._safe_error(error)}", category="error")
            if name == "OBS status":
                self._mark_obs_offline()
            return
        if callback:
            callback(result)

    @staticmethod
    def _safe_error(error: Exception) -> str:
        if isinstance(error, ValidationError):
            messages = [item["msg"] for item in error.errors(include_input=False)]
            return "; ".join(messages)
        return str(error)

    def connect_obs(self) -> None:
        try:
            config = ObsConfig(host=self.obs_host.text().strip(), port=int(self.obs_port.text()))
        except (ValueError, ValidationError) as exc:
            self.record_event(f"OBS settings rejected: {self._safe_error(exc)}", category="error")
            return
        password = self.obs_password.text() or None
        if password is None:
            try:
                password = get_credential(
                    OBS_CREDENTIAL_SERVICE,
                    f"{config.host}:{config.port}",
                )
            except RuntimeError as exc:
                self.record_event(f"OBS credential lookup failed: {exc}", category="error")
                return
        if password:
            self._sensitive_values.add(password)
        self.obs_password.clear()
        self._auto_reconnect = True
        self._last_connect_attempt = time.monotonic()
        self._set_obs_connecting(True)
        self._submit(
            "OBS connect",
            lambda: (self.obs.reconfigure(config), self.obs.connect(password)),
            lambda _result: self._obs_connected(),
        )

    def _obs_connected(self) -> None:
        self.record_event("Connected to OBS WebSocket")
        self._set_obs_connecting(False)
        for index, creator in enumerate(self.config.creators):
            if not creator.srt_url:
                continue
            udp_url = (
                f"udp://127.0.0.1:{LOCAL_FEED_UDP_PORT_START + index}"
                "?fifo_size=1000000&overrun_nonfatal=1"
            )
            self._submit(
                f"Configure OBS feed {creator.name}",
                lambda source=creator.source_name, url=udp_url: self.obs.set_media_source_url(
                    source, url
                ),
                lambda _result, name=creator.name: self.record_event(
                    f"Assigned {name} feed to its OBS media source"
                ),
            )
        self.load_scenes()
        self.refresh_status()

    def disconnect_obs(self) -> None:
        self._auto_reconnect = False
        self._submit(
            "OBS disconnect",
            self.obs.disconnect,
            lambda _result: self._mark_obs_offline(),
        )

    def load_scenes(self) -> None:
        if not self.obs.connected():
            return

        def loaded(scenes: list[str]) -> None:
            for combo in (self.scene_combo, self.live_scene_combo):
                current = combo.currentText()
                combo.blockSignals(True)
                combo.clear()
                combo.addItems(scenes)
                if current in scenes:
                    combo.setCurrentText(current)
                combo.blockSignals(False)
            self._sync_layouts(scenes)

        self._submit("Load OBS scenes", self.obs.get_scenes, loaded)

    def _sync_layouts(self, scenes: list[str]) -> None:
        self.layout_combo.blockSignals(True)
        self.layout_combo.clear()
        self.layout_combo.addItem("Configured scene layouts", "")
        for label, scene in self.config.layouts.items():
            if scene in scenes:
                self.layout_combo.addItem(label, scene)
        self.layout_combo.blockSignals(False)
        if self.layout_combo.count() == 1:
            self.layout_combo.setEnabled(False)
        else:
            self.layout_combo.setEnabled(True)
        self._decision_engine.set_available_scenes(set(scenes))
        creator_names = {creator.name for creator in self.config.creators}
        valid_rules = {
            creator: scene
            for creator, scene in self.config.settings.director_rules.items()
            if creator in creator_names and scene in scenes
        }
        self.auto_button.setEnabled(bool(valid_rules))
        self.auto_button.setToolTip(
            "Rule-based directing using creator feed availability"
            if valid_rules
            else "Add valid creator-to-scene entries to director_rules in config.json"
        )

    def _switch_live_scene(self) -> None:
        scene = self.live_scene_combo.currentText()
        if not scene:
            self.record_event("No OBS scene is selected", category="warning")
            return
        self._change_scene(scene)

    def switch_scene(self) -> None:
        scene = self.scene_combo.currentText()
        if not scene:
            self.record_event("No OBS scene is selected", category="warning")
            return
        self._change_scene(scene)

    def _change_scene(self, scene: str) -> None:
        if not self._require_obs():
            return
        self._activate_manual_override()
        self._submit(
            "Switch scene",
            lambda: self.obs.set_scene(scene),
            lambda _result: (self.record_event(f"Scene switched to {scene}"), self.refresh_status()),
        )

    def _apply_layout(self, index: int) -> None:
        scene = self.layout_combo.itemData(index)
        if scene:
            self._change_scene(str(scene))

    def start_production(self) -> None:
        self._activate_manual_override()
        self._run_obs_action("Start stream", self.obs.start_stream)

    def stop_production(self) -> None:
        self._activate_manual_override()
        self._run_obs_action("Stop stream", self.obs.stop_stream)

    def start_recording(self) -> None:
        self._run_obs_action("Start recording", self.obs.start_record)

    def stop_recording(self) -> None:
        self._run_obs_action("Stop recording", self.obs.stop_record)

    def _run_obs_action(self, name: str, action: Callable[[], None]) -> None:
        if not self._require_obs():
            return
        self._submit(
            name,
            action,
            lambda _result: (self.record_event(f"{name} requested"), self.refresh_status()),
        )

    def select_creator(self, source_name: str) -> None:
        scene = self.scene_status.text().replace("Active scene: ", "")
        if not self._require_obs() or scene in {"—", "Unknown"}:
            return
        self._activate_manual_override()
        source_names = [creator.source_name for creator in self.config.creators]
        self._submit(
            "Select creator",
            lambda: self.obs.select_creator(scene, source_name, source_names),
            lambda _result: (self.record_event(f"Selected source {source_name} on air"), self.refresh_status()),
        )

    def set_creator_source(self, source_name: str, enabled: bool) -> None:
        scene = self.scene_status.text().replace("Active scene: ", "")
        if not self._require_obs() or scene in {"—", "Unknown"}:
            return
        self._activate_manual_override()
        card = next((item for item in self.creator_cards if item.creator.source_name == source_name), None)

        def changed(_result: Any) -> None:
            if card:
                card.set_source_enabled(enabled)
            self.record_event(f"OBS source {source_name} {'enabled' if enabled else 'disabled'}")

        self._submit(
            "Set creator source",
            lambda: self.obs.set_scene_item(scene, source_name, enabled),
            changed,
        )

    def set_creator_mute(self, source: str, muted: bool) -> None:
        self._run_obs_action(
            "Set audio mute",
            lambda: self.obs.set_input_mute(source, muted),
        )

    def set_creator_volume(self, source: str, volume_db: float) -> None:
        self._run_obs_action(
            "Set audio volume",
            lambda: self.obs.set_input_volume(source, volume_db),
        )

    def configure_feed(self, index: int, url: str, secret: str) -> None:
        creator = self.config.creators[index]
        if secret:
            self._sensitive_values.add(secret)
        url = url.strip()
        stream_name = None
        try:
            if url:
                parsed = urlsplit(url)
                stream_name = media_read_stream_name(url)
            else:
                parsed = None
        except ValueError as exc:
            self.record_event(f"Invalid media SRT URL: {self._safe_error(exc)}", category="error")
            return
        query = parse_qsl(parsed.query, keep_blank_values=True) if parsed else []
        embedded = [value for key, value in query if key == "passphrase"]
        if embedded:
            if stream_name:
                self.record_event(
                    "MediaMTX read credentials belong in the secret field, not the URL",
                    category="error",
                )
                return
            if secret:
                self.record_event(
                    "Enter the SRT passphrase in the credential field, not in the URL",
                    category="error",
                )
                return
            secret = embedded[-1]
            query = [(key, value) for key, value in query if key != "passphrase"]
            url = urlunsplit(parsed._replace(query=urlencode(query)))
        credential_service = (
            MEDIA_READ_TOKEN_SERVICE if stream_name else SRT_CREDENTIAL_SERVICE
        )
        previous_secret = None
        try:
            if url and not secret:
                secret = get_credential(credential_service, creator.name) or ""
            if url and not secret:
                self.record_event(
                    "Enter the MediaMTX read token or SRT passphrase in the secret field",
                    category="error",
                )
                return
            if url and not stream_name and not 10 <= len(secret) <= 79:
                self.record_event(
                    "SRT passphrases must be between 10 and 79 characters",
                    category="error",
                )
                return
            if url and stream_name and len(secret) < 16:
                self.record_event("MediaMTX read token is missing or too short", category="error")
                return
            if secret:
                self._sensitive_values.add(secret)
        except RuntimeError as exc:
            self.record_event(
                f"Unable to access Windows Credential Manager: {self._safe_error(exc)}",
                category="error",
            )
            return
        if url and not stream_name:
            try:
                for other_index, other in enumerate(self.config.creators):
                    if other_index == index or not other.srt_url:
                        continue
                    if media_read_stream_name(other.srt_url):
                        continue
                    other_secret = self._creator_passphrase(other)
                    if secret == other_secret:
                        self.record_event(
                            "Each configured creator feed must use a unique SRT passphrase",
                            category="error",
                        )
                        return
            except RuntimeError as exc:
                self.record_event(
                    f"Unable to validate existing SRT credentials: {exc}",
                    category="error",
                )
                return
        old_credential_service = (
            SRT_CREDENTIAL_SERVICE
            if stream_name
            else MEDIA_READ_TOKEN_SERVICE
        )
        try:
            if url:
                previous_secret = get_credential(credential_service, creator.name)
                set_credential(credential_service, creator.name, secret)
            self.config.save_creator_feed(index, url)
            if not url:
                delete_credential(SRT_CREDENTIAL_SERVICE, creator.name)
                delete_credential(MEDIA_READ_TOKEN_SERVICE, creator.name)
        except (ValueError, OSError, ValidationError, RuntimeError) as exc:
            try:
                if url and previous_secret is not None:
                    set_credential(credential_service, creator.name, previous_secret)
                elif url:
                    delete_credential(credential_service, creator.name)
            except (OSError, RuntimeError) as rollback_error:
                logger.error(
                    "media_credential_rollback_failed",
                    error_type=type(rollback_error).__name__,
                )
            self.record_event(f"Feed settings rejected: {self._safe_error(exc)}", category="error")
            return
        if url:
            try:
                delete_credential(old_credential_service, creator.name)
            except RuntimeError as exc:
                self.record_event(
                    f"Feed saved, but old credential cleanup failed: {self._safe_error(exc)}",
                    category="warning",
                )
        try:
            for worker in self.feed_workers:
                worker.stop()
        except RuntimeError as exc:
            self.record_event(f"Unable to stop prior SRT worker: {exc}", category="error")
            return
        self._start_feed_workers()
        self.record_event(f"Saved SRT settings for {creator.name}")

    @staticmethod
    def _creator_passphrase(creator) -> str | None:
        if media_read_stream_name(creator.srt_url):
            return None
        parsed = urlsplit(creator.srt_url)
        embedded = dict(parse_qsl(parsed.query)).get("passphrase")
        if embedded:
            return embedded
        return get_credential(SRT_CREDENTIAL_SERVICE, creator.name)

    def _start_feed_workers(self) -> None:
        self.feed_workers = []
        self._feed_startup_errors = self._validate_feed_credentials()
        for index, creator in enumerate(self.config.creators):
            self._start_feed(index, creator)

    def _validate_feed_credentials(self) -> dict[int, str]:
        errors: dict[int, str] = {}
        seen: dict[str, int] = {}
        for index, creator in enumerate(self.config.creators):
            if not creator.srt_url:
                continue
            try:
                stream_name = media_read_stream_name(creator.srt_url)
                service = MEDIA_READ_TOKEN_SERVICE if stream_name else SRT_CREDENTIAL_SERVICE
                secret = get_credential(service, creator.name)
            except RuntimeError:
                errors[index] = "Windows Credential Manager is unavailable"
                continue
            if not secret:
                errors[index] = (
                    "MediaMTX read token is missing from Windows Credential Manager"
                    if stream_name
                    else "SRT passphrase is missing from Windows Credential Manager"
                )
                continue
            self._sensitive_values.add(secret)
            if stream_name:
                continue
            if secret in seen:
                errors[index] = "SRT passphrase is reused by another creator feed"
                errors[seen[secret]] = "SRT passphrase is reused by another creator feed"
            else:
                seen[secret] = index
        for index, message in errors.items():
            self.record_event(f"{self.config.creators[index].name}: {message}", category="error")
        return errors

    def _start_feed(self, index: int, creator) -> None:
        passphrase = None
        access_token = None
        output_udp_port = LOCAL_FEED_UDP_PORT_START + index
        if index in self._feed_startup_errors:
            self.creator_cards[index].set_feed_state("error", self._feed_startup_errors[index])
            self.feed_workers.append(
                SrtFeedWorker(creator, output_udp_port=output_udp_port)
            )
            return
        if creator.srt_url:
            stream_name = media_read_stream_name(creator.srt_url)
            credential_service = (
                MEDIA_READ_TOKEN_SERVICE if stream_name else SRT_CREDENTIAL_SERVICE
            )
            parsed = urlsplit(creator.srt_url)
            query = parse_qsl(parsed.query, keep_blank_values=True)
            embedded = [value for key, value in query if key == "passphrase"]
            if embedded:
                if stream_name:
                    self._feed_startup_errors[index] = (
                        "MediaMTX read credentials must not be embedded in the SRT URL"
                    )
                    self.creator_cards[index].set_feed_state(
                        "error", self._feed_startup_errors[index]
                    )
                    self.feed_workers.append(
                        SrtFeedWorker(creator, output_udp_port=output_udp_port)
                    )
                    return
                passphrase = embedded[-1]
                self._sensitive_values.add(passphrase)
                clean_query = [(key, value) for key, value in query if key != "passphrase"]
                clean_url = urlunsplit(parsed._replace(query=urlencode(clean_query)))
                try:
                    set_credential(SRT_CREDENTIAL_SERVICE, creator.name, passphrase)
                    self.config.save_creator_feed(index, clean_url)
                    creator = self.config.creators[index]
                except (OSError, RuntimeError, ValidationError) as exc:
                    self._feed_startup_errors[index] = (
                        f"Unable to migrate SRT credential: {self._safe_error(exc)}"
                    )
                    self.creator_cards[index].set_feed_state(
                        "error", self._feed_startup_errors[index]
                    )
                    self.feed_workers.append(SrtFeedWorker(creator))
                    return
            else:
                try:
                    secret = get_credential(credential_service, creator.name)
                    if stream_name:
                        access_token = secret
                    else:
                        passphrase = secret
                except RuntimeError as exc:
                    self.record_event(
                        f"Cannot access Windows Credential Manager for {creator.name}: {exc}",
                        category="error",
                    )
        if passphrase:
            self._sensitive_values.add(passphrase)
        if access_token:
            self._sensitive_values.add(access_token)
        worker = SrtFeedWorker(
            creator,
            passphrase=passphrase,
            access_token=access_token,
            output_udp_port=output_udp_port,
        )
        worker.state_changed.connect(
            lambda state, detail, feed_index=index: self._feed_state(feed_index, state, detail)
        )
        worker.frame_ready.connect(
            lambda image, feed_index=index: self.creator_cards[feed_index].set_frame(image)
        )
        worker.metrics_changed.connect(
            lambda metrics, feed_index=index: self.creator_cards[feed_index].set_feed_metrics(metrics)
        )
        if len(self.feed_workers) <= index:
            self.feed_workers.append(worker)
        else:
            self.feed_workers[index] = worker
        worker.start()

    def _feed_state(self, index: int, state: str, detail: str) -> None:
        self.creator_cards[index].set_feed_state(state, detail)
        if state in {"error", "reconnecting", "connected"}:
            self.record_event(f"{self.config.creators[index].name}: {detail}", category=state)
        event = self._event_detector.observe(self.config.creators[index].name, state)
        if event:
            self.record_event(
                f"{event.creator} feed classified as {event.kind}",
                category="production",
            )
            decision = self._decision_engine.update(event)
            if decision:
                self._apply_director_decision(decision.scene, decision.reason)

    def _toggle_auto_director(self, enabled: bool) -> None:
        if enabled and (
            self.manual_override_button.isChecked() or not self.auto_button.isEnabled()
        ):
            self.auto_button.blockSignals(True)
            self.auto_button.setChecked(False)
            self.auto_button.blockSignals(False)
            return
        if enabled:
            self.manual_override_button.setChecked(False)
            self.manual_mode.set_status("AUTOMATIC RULES ACTIVE", "good")
            self.record_event("Rule-based automatic director enabled", category="production")
            self._evaluate_director()
        else:
            self.manual_mode.set_status(
                "MANUAL CONTROL ACTIVE"
                if self.manual_override_button.isChecked()
                else "MANUAL CONTROL READY"
            )
            self.record_event("Automatic director disabled", category="production")

    def _toggle_manual_override(self, enabled: bool) -> None:
        if enabled:
            self.auto_button.blockSignals(True)
            self.auto_button.setChecked(False)
            self.auto_button.blockSignals(False)
            self._director_pending_scene = None
            self.manual_mode.set_status("MANUAL CONTROL ACTIVE")
            self.record_event("Manual production override enabled", category="production")
        elif not self.auto_button.isChecked():
            self.manual_mode.set_status("MANUAL CONTROL READY")
            self.record_event("Manual override released", category="production")

    def _activate_manual_override(self) -> None:
        if not self.manual_override_button.isChecked():
            self.manual_override_button.setChecked(True)

    def _evaluate_director(self) -> None:
        decision = self._decision_engine.current_decision()
        if decision:
            self._apply_director_decision(decision.scene, decision.reason)

    def _apply_director_decision(self, scene: str, reason: str) -> None:
        if (
            not self.auto_button.isChecked()
            or self.manual_override_button.isChecked()
            or not self.obs.connected()
            or scene == self._director_pending_scene
            or scene == self.scene_status.text().replace("Active scene: ", "")
        ):
            return
        self._director_pending_scene = scene

        def applied(_result: Any) -> None:
            self._director_pending_scene = None
            self.record_event(
                f"Automatic Director: {reason}; switched to {scene}",
                category="production",
            )
            self.refresh_status()

        self._submit(
            "Automatic scene switch",
            lambda: self.obs.set_scene(scene),
            applied,
        )

    def refresh_status(self) -> None:
        if self._shutting_down:
            return
        self._refresh_remote_ui()
        if not self.obs.connected():
            self._mark_obs_offline()
            if self._auto_reconnect and time.monotonic() - self._last_connect_attempt >= 10:
                self._last_connect_attempt = time.monotonic()
                self._set_obs_connecting(True)
                self._submit(
                    "OBS reconnect",
                    self.obs.connect,
                    lambda _result: self._obs_connected(),
                )
            return
        if self._poll_pending:
            return
        self._poll_pending = True

        def poll() -> dict[str, Any]:
            try:
                status = self.obs.get_status()
            except Exception:
                self.obs.disconnect()
                raise
            preview = None
            preview_error = None
            items = []
            audio_states = {}
            if status["scene"] and status["scene"] != "Unknown":
                try:
                    preview = self.obs.get_program_preview(status["scene"])
                except RuntimeError as exc:
                    preview_error = str(exc)
                try:
                    items = self.obs.get_scene_items(status["scene"])
                except RuntimeError as exc:
                    logger.warning("obs_scene_items_unavailable", error=str(exc))
            for creator in self.config.creators:
                try:
                    audio_states[creator.audio_source] = self.obs.get_input_audio_state(
                        creator.audio_source
                    )
                except RuntimeError:
                    audio_states[creator.audio_source] = None
            return {
                "status": status,
                "preview": preview,
                "preview_error": preview_error,
                "items": items,
                "audio_states": audio_states,
            }

        self._submit("OBS status", poll, self._update_status)

    def _update_status(self, result: dict[str, Any]) -> None:
        status = result["status"]
        self._set_obs_connecting(False)
        self.sidebar_status.set_status("OBS Connected", "good")
        self.obs_status.set_status("OBS Connected", "good")
        self.connection_status.setText("OBS WebSocket connected")
        self.production_status.set_status(
            "Live" if status["streaming"] else "Production ready",
            "good" if status["streaming"] else "neutral",
        )
        self.start_button.setEnabled(not status["streaming"])
        self.stop_button.setEnabled(status["streaming"])
        self.scene_status.setText(f"Active scene: {status['scene']}")
        self.recording_status.setText(
            "Recording: active" if status["recording"] else "Recording: inactive"
        )
        self.duration_status.setText(
            f"Stream duration: {self._format_duration(status['stream_duration_ms'])}"
            if status["streaming"]
            else "Stream duration: 00:00:00"
        )
        for combo in (self.scene_combo, self.live_scene_combo):
            if status["scene"] in [combo.itemText(i) for i in range(combo.count())]:
                combo.blockSignals(True)
                combo.setCurrentText(status["scene"])
                combo.blockSignals(False)
        item_states = {item["source_name"]: item["enabled"] for item in result["items"]}
        for card in self.creator_cards:
            card.set_obs_available(True)
            if card.creator.source_name in item_states:
                card.set_source_enabled(item_states[card.creator.source_name])
        for channel in self.audio_channels:
            audio_state = result["audio_states"].get(channel.source)
            channel.set_enabled(audio_state is not None)
            if audio_state is not None:
                channel.set_audio_state(audio_state["muted"], audio_state["volume_db"])
        preview = result["preview"]
        if preview:
            image = QImage.fromData(preview)
            if not image.isNull():
                self._set_preview(image)
        elif result["preview_error"]:
            self.program_preview.setText("OBS connected; program preview unavailable")
            self.live_preview.setText("OBS connected; program preview unavailable")

    def _set_preview(self, image: QImage) -> None:
        for label in (self.program_preview, self.live_preview):
            label.setPixmap(
                QPixmap.fromImage(image).scaled(
                    label.size(),
                    Qt.AspectRatioMode.KeepAspectRatio,
                    Qt.TransformationMode.SmoothTransformation,
                )
            )
            label.setText("")

    @staticmethod
    def _format_duration(duration_ms: Any) -> str:
        if not isinstance(duration_ms, (int, float)) or duration_ms < 0:
            return "—"
        seconds = int(duration_ms / 1000)
        hours, remainder = divmod(seconds, 3600)
        minutes, seconds = divmod(remainder, 60)
        return f"{hours:02d}:{minutes:02d}:{seconds:02d}"

    def _mark_obs_offline(self) -> None:
        self.sidebar_status.set_status("OBS Disconnected", "error")
        self.obs_status.set_status("OBS Offline", "error")
        self.production_status.set_status("Manual control available", "neutral")
        self.connection_status.setText("OBS not connected")
        self.scene_status.setText("Active scene: —")
        self.start_button.setEnabled(False)
        self.stop_button.setEnabled(False)
        for card in self.creator_cards:
            card.set_obs_available(False)
        for channel in self.audio_channels:
            channel.set_enabled(False)
        self.program_preview.setText("Connect to local OBS to display its program output")
        self.program_preview.setPixmap(QPixmap())
        self.live_preview.setText("Connect to local OBS to view the program output")
        self.live_preview.setPixmap(QPixmap())

    def _set_obs_connecting(self, connecting: bool) -> None:
        if connecting:
            self.obs_status.set_status("Connecting to OBS", "warning")
            self.sidebar_status.set_status("OBS Connecting", "warning")

    def _require_obs(self) -> bool:
        if self.obs.connected():
            return True
        self.record_event("Connect to OBS before using this control", category="warning")
        return False

    def record_event(self, message: str, category: str = "info") -> None:
        for secret in self._sensitive_values:
            if secret:
                message = message.replace(secret, "[REDACTED]")
        timestamp = datetime.now().strftime("%H:%M:%S")
        if hasattr(self, "timeline"):
            self.timeline.add(f"{timestamp}  ·  {message}")
        logger.info("application_event", category=category, message=message)
        try:
            self.event_store.record(category, message)
        except sqlite3.Error as exc:
            logger.error("event_persistence_failed", error=str(exc))
            if hasattr(self, "timeline"):
                self.timeline.add(f"{timestamp}  ·  Event history database write failed")

    def _restore_events(self) -> None:
        try:
            for occurred_at, category, message in reversed(self.event_store.recent()):
                formatted = occurred_at.replace("T", " ")[:19]
                self.timeline.add(f"{formatted}  ·  [{category}] {message}")
        except sqlite3.Error as exc:
            logger.error("event_history_load_failed", error=str(exc))
            self.timeline.add("Event history could not be loaded from SQLite")

    def apply_theme(self) -> None:
        self.setStyleSheet("""
        QWidget { color: #e6edf6; background: #0b111a; font-size: 12px; }
        QMainWindow { background: #0b111a; }
        #sidebar { background: #101925; border-right: 1px solid #233143; min-width: 232px; max-width: 232px; }
        #brand { color: #65e6cf; font-size: 22px; font-weight: 800; letter-spacing: 1.5px; }
        #brandSubline { color: #8293a8; font-size: 9px; font-weight: 700; letter-spacing: 2px; padding-left: 2px; }
        #sidebarSection, #eyebrow { color: #8293a8; font-size: 9px; font-weight: 750; letter-spacing: 1.5px; padding-left: 10px; }
        #navButton { text-align: left; border: 1px solid transparent; border-radius: 9px; padding: 9px 11px; color: #a8b5c5; background: transparent; }
        #navButton:hover { background: #1a2735; color: #f2f7fc; }
        #navButton:checked { background: #172f35; color: #a6f5e8; border: 1px solid #285057; border-left: 3px solid #65e6cf; padding-left: 9px; font-weight: 700; }
        #topbar { background: #111a26; border-bottom: 1px solid #233143; }
        #workspace { color: #f2f7fc; font-size: 15px; font-weight: 700; }
        #operatorLabel { color: #a8b5c5; padding-left: 8px; }
        QLabel { background: transparent; }
        #pageTitle { color: #f2f7fc; font-size: 25px; font-weight: 750; padding-top: 2px; }
        #pageSubtitle { color: #9eacbd; font-size: 13px; padding-bottom: 2px; }
        #panel { background: #141e2b; border: 1px solid #26364a; border-radius: 14px; }
        #panelTitle { color: #8af0dc; font-size: 11px; font-weight: 750; letter-spacing: 1px; padding-bottom: 7px; }
        #heroPanel { background: qlineargradient(x1:0, y1:0, x2:1, y2:1, stop:0 #182c3e, stop:1 #16332f); border: 1px solid #2d4d55; border-radius: 17px; }
        #heroEyebrow { color: #71e9d4; font-size: 9px; font-weight: 800; letter-spacing: 1.6px; }
        #heroTitle { color: #f3f8fc; font-size: 27px; font-weight: 800; }
        #heroSubtitle { color: #b6c8d4; font-size: 13px; }
        #heroSecondaryButton { background: #1a3340; border-color: #3a6470; color: #d3f8f2; }
        #heroSecondaryButton:hover { background: #21424c; border-color: #65a6a8; }
        #stepCard { background: #111b27; border: 1px solid #26384a; border-radius: 12px; }
        #stepNumber { color: #65e6cf; font-size: 11px; font-weight: 800; letter-spacing: 1px; }
        #stepTitle { color: #f2f7fc; font-size: 14px; font-weight: 700; }
        #stepButton { background: #1b2b39; border-color: #34495c; padding: 6px 12px; }
        #stepButton:hover { background: #23384a; border-color: #65a6a8; }
        #infoBanner { background: #142a32; border: 1px solid #28515a; border-radius: 11px; }
        #infoText { color: #b7d9de; }
        #warningPanel { background: #2a2119; border: 1px solid #6b5030; border-radius: 10px; }
        #warningText { color: #f2d5a5; }
        #creatorCard { background: #111b27; border: 1px solid #2a3b4e; border-radius: 12px; }
        #creatorCard:hover { border-color: #47717a; }
        #creatorVideo { background: #080d14; border-bottom: 1px solid #2a3b4e; min-height: 135px; color: #8293a8; }
        #programPreview { background: #080d14; border: 1px solid #2a3b4e; border-radius: 12px; min-height: 220px; color: #8293a8; }
        #creatorName { color: #f2f7fc; font-size: 13px; font-weight: 700; }
        #muted { color: #9eacbd; }
        #smallPill, #statusPill { background: #1a2735; border: 1px solid #36485b; border-radius: 12px; padding: 5px 9px; color: #bfcbda; font-size: 10px; font-weight: 650; }
        #statusPill { padding: 7px 10px; }
        #smallPill[state="good"], #statusPill[state="good"] { color: #9bf0d1; background: #15342e; border-color: #347264; }
        #smallPill[state="warning"], #statusPill[state="warning"] { color: #f6d28e; background: #302719; border-color: #765d31; }
        #smallPill[state="error"], #statusPill[state="error"] { color: #ffabb7; background: #341f29; border-color: #774653; }
        QPushButton { color: #e6edf6; background: #1a2735; border: 1px solid #36485b; border-radius: 9px; padding: 9px 13px; min-height: 21px; font-weight: 650; }
        QPushButton:hover { background: #223448; border-color: #5b7788; }
        QPushButton:pressed { background: #121d29; }
        QPushButton:focus, QLineEdit:focus, QComboBox:focus { border-color: #65e6cf; }
        QPushButton:checked { color: #a6f5e8; background: #17383a; border-color: #4b9b8e; }
        QPushButton:disabled { color: #6e7d8f; background: #151e29; border-color: #283748; }
        #successButton { color: #06221d; background: #65e6cf; border-color: #65e6cf; font-weight: 800; }
        #successButton:hover { background: #8af0dc; border-color: #8af0dc; }
        #dangerButton { color: #ffb4c0; background: #341f29; border-color: #774653; }
        #dangerButton:hover { background: #452633; border-color: #b75c71; }
        QComboBox, QLineEdit { color: #edf4fb; background: #0e1722; border: 1px solid #36485b; border-radius: 9px; padding: 9px 11px; min-height: 23px; selection-background-color: #28645f; }
        QComboBox QAbstractItemView { color: #edf4fb; background: #141e2b; selection-background-color: #244e51; border: 1px solid #36485b; }
        QSlider::groove:horizontal { height: 5px; background: #35485c; border-radius: 2px; }
        QSlider::sub-page:horizontal { background: #65e6cf; border-radius: 2px; }
        QSlider::handle:horizontal { width: 14px; margin: -5px 0; border: 2px solid #101925; border-radius: 7px; background: #a6f5e8; }
        #audioChannel { background: #111b27; border: 1px solid #2a3b4e; border-radius: 10px; }
        #timeline { color: #c6d3e1; background: #0e1722; border: 1px solid #2a3b4e; border-radius: 10px; min-height: 150px; padding: 8px; }
        QTableWidget { color: #dce6f1; background: #0e1722; alternate-background-color: #131e2b; gridline-color: #26384b; border: 1px solid #26384b; border-radius: 9px; }
        QHeaderView::section { color: #8af0dc; background: #182637; border: none; border-bottom: 1px solid #36485b; padding: 9px; font-weight: 700; }
        QScrollArea, #scroll { border: none; }
        QScrollBar:vertical { width: 10px; background: transparent; margin: 3px; }
        QScrollBar::handle:vertical { min-height: 28px; background: #36485b; border-radius: 4px; }
        QScrollBar::handle:vertical:hover { background: #5b7788; }
        QScrollBar::add-line:vertical, QScrollBar::sub-line:vertical { height: 0; }
        QToolTip { color: #f2f7fc; background: #1a2735; border: 1px solid #526a7c; padding: 6px 8px; }
        """)

    def closeEvent(self, event) -> None:
        self._shutting_down = True
        self.timer.stop()
        if self.relay_client and self.relay_client.isRunning():
            self.relay_client.stop(send_leave=True)
            self.relay_client.wait(12000)
            self.relay_client = None
        for participant_id in list(self.remote_workers):
            try:
                self._stop_remote_worker(participant_id)
            except RuntimeError as exc:
                logger.error(
                    "remote_feed_shutdown_failed",
                    participant_id=participant_id,
                    error=str(exc),
                )
        session = self.remote_sessions.active_session()
        if session:
            try:
                self.remote_sessions.end_session(str(session["id"]))
            except (RemoteSessionError, RuntimeError) as exc:
                logger.error("remote_session_shutdown_failed", error=str(exc))
        if self.remote_gateway:
            try:
                self.remote_gateway.stop()
            except RuntimeError as exc:
                logger.error("remote_gateway_shutdown_failed", error=str(exc))
            self.remote_gateway = None
        if self.media_publisher:
            try:
                self.media_publisher.stop()
            except RuntimeError as exc:
                logger.error("media_publisher_shutdown_failed", error=str(exc))
            self.media_publisher = None
        for worker in self.feed_workers:
            try:
                worker.stop()
            except RuntimeError as exc:
                logger.error("feed_shutdown_failed", error=str(exc))
        self._submit("OBS shutdown", self.obs.disconnect)
        if not self._task_pool.waitForDone(5000):
            logger.error("background_tasks_did_not_finish_before_shutdown")
        event.accept()
