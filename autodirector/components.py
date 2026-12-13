from __future__ import annotations

from PySide6.QtCore import Qt, Signal
from PySide6.QtGui import QImage, QPixmap
from PySide6.QtWidgets import (
    QFrame,
    QHBoxLayout,
    QLabel,
    QPlainTextEdit,
    QPushButton,
    QSlider,
    QVBoxLayout,
    QWidget,
)


def panel(title: str) -> tuple[QFrame, QVBoxLayout]:
    frame = QFrame()
    frame.setObjectName("panel")
    layout = QVBoxLayout(frame)
    layout.setContentsMargins(14, 14, 14, 14)
    heading = QLabel(title)
    heading.setObjectName("panelTitle")
    layout.addWidget(heading)
    return frame, layout


class StatusPill(QLabel):
    def set_status(self, text: str, state: str = "neutral") -> None:
        self.setText(text)
        self.setProperty("state", state)
        self.style().unpolish(self)
        self.style().polish(self)


class VideoSurface(QLabel):
    def __init__(self, empty_text: str):
        super().__init__(empty_text)
        self._image: QImage | None = None
        self.setObjectName("videoSurface")
        self.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self.setMinimumSize(240, 135)
        self.setScaledContents(False)

    def set_frame(self, image: QImage) -> None:
        self._image = image
        self._render()

    def clear_frame(self, message: str) -> None:
        self._image = None
        self.setPixmap(QPixmap())
        self.setText(message)

    def has_frame(self) -> bool:
        return self._image is not None

    def resizeEvent(self, event) -> None:
        super().resizeEvent(event)
        self._render()

    def _render(self) -> None:
        if self._image is None or self.width() <= 0 or self.height() <= 0:
            return
        self.setText("")
        self.setPixmap(QPixmap.fromImage(self._image).scaled(
            self.size(),
            Qt.AspectRatioMode.KeepAspectRatio,
            Qt.TransformationMode.SmoothTransformation,
        ))


class CreatorCard(QFrame):
    mute_requested = Signal(str, bool)
    volume_requested = Signal(str, float)
    select_requested = Signal(str)
    source_enabled_requested = Signal(str, bool)

    def __init__(self, creator):
        super().__init__()
        self.creator = creator
        self.audio_source = creator.audio_source
        self._source_enabled = False
        self.setObjectName("creatorCard")
        layout = QVBoxLayout(self)
        layout.setContentsMargins(0, 0, 0, 0)
        layout.setSpacing(0)

        self.video = VideoSurface("SRT feed not configured")
        self.video.setObjectName("creatorVideo")
        layout.addWidget(self.video)

        footer = QWidget()
        footer_layout = QVBoxLayout(footer)
        footer_layout.setContentsMargins(12, 10, 12, 12)
        top = QHBoxLayout()
        name_label = QLabel(creator.name)
        name_label.setObjectName("creatorName")
        top.addWidget(name_label)
        top.addStretch()
        self.connection = StatusPill("Not configured")
        self.connection.setObjectName("smallPill")
        top.addWidget(self.connection)
        footer_layout.addLayout(top)

        self.metrics = QLabel(
            f"Output: {creator.width}×{creator.height} @ {creator.fps} fps (configured)\n"
            "Source: waiting for metadata · bitrate: not reported · dropped: not reported"
        )
        self.metrics.setObjectName("muted")
        self.metrics.setWordWrap(True)
        footer_layout.addWidget(self.metrics)
        audio_line = QHBoxLayout()
        self.audio_activity = QLabel("Audio activity: not measured")
        self.audio_activity.setObjectName("muted")
        audio_line.addWidget(self.audio_activity)
        audio_line.addStretch()
        footer_layout.addLayout(audio_line)

        controls = QHBoxLayout()
        self.on_air = QPushButton("Select on air")
        self.on_air.clicked.connect(lambda: self.select_requested.emit(self.creator.source_name))
        controls.addWidget(self.on_air)
        self.source_toggle = QPushButton("Source off")
        self.source_toggle.setCheckable(True)
        self.source_toggle.clicked.connect(self._toggle_source)
        controls.addWidget(self.source_toggle)
        footer_layout.addLayout(controls)
        layout.addWidget(footer)

    def _toggle_source(self, enabled: bool) -> None:
        self.source_toggle.setText("Source on" if enabled else "Source off")
        self.source_enabled_requested.emit(self.creator.source_name, enabled)

    def set_frame(self, image: QImage) -> None:
        self.video.set_frame(image)

    def set_feed_state(self, state: str, detail: str) -> None:
        labels = {
            "disabled": ("Not configured", "neutral", "SRT URL not configured"),
            "connecting": ("Connecting", "warning", detail),
            "connected": ("Connected", "good", detail),
            "reconnecting": ("Reconnecting", "warning", detail),
            "error": ("Connection error", "error", detail),
            "disconnected": ("Disconnected", "neutral", detail),
        }
        text, color, video_message = labels.get(state, (state, "neutral", detail))
        self.connection.set_status(text, color)
        if state != "connected":
            self.video.clear_frame(video_message)
        elif not self.video.has_frame():
            self.video.setText("Waiting for first decoded frame")

    def set_feed_metrics(self, metrics: dict) -> None:
        source_size = "not reported"
        if metrics.get("source_width") and metrics.get("source_height"):
            source_size = f"{metrics['source_width']}×{metrics['source_height']}"
        source_fps = metrics.get("source_fps")
        source_fps_text = f"{source_fps:g} fps" if isinstance(source_fps, (int, float)) else "not reported"
        decoded_fps = metrics.get("decoded_fps")
        decoded_text = f"{decoded_fps:g} fps decoded" if decoded_fps is not None else "waiting for frames"
        reconnects = metrics.get("reconnections", 0)
        self.metrics.setText(
            f"Output: {self.creator.width}×{self.creator.height} @ {self.creator.fps} fps (configured)\n"
            f"Source: {source_size} · {source_fps_text} · {decoded_text} · "
            f"bitrate/drops/latency: not reported · reconnects: {reconnects}"
        )

    def set_obs_available(self, available: bool) -> None:
        self.on_air.setEnabled(available)
        self.source_toggle.setEnabled(available)

    def set_source_enabled(self, enabled: bool) -> None:
        self.source_toggle.blockSignals(True)
        self.source_toggle.setChecked(enabled)
        self.source_toggle.setText("Source on" if enabled else "Source off")
        self.source_toggle.blockSignals(False)
        self._source_enabled = enabled


class AudioChannel(QFrame):
    mute_requested = Signal(str, bool)
    volume_requested = Signal(str, float)

    def __init__(self, name: str, source: str):
        super().__init__()
        self.source = source
        self.setObjectName("audioChannel")
        layout = QHBoxLayout(self)
        layout.setContentsMargins(10, 8, 10, 8)
        title = QLabel(name)
        title.setFixedWidth(115)
        layout.addWidget(title)
        self.slider = QSlider(Qt.Orientation.Horizontal)
        self.slider.setRange(-60, 6)
        self.slider.setValue(-12)
        self.slider.valueChanged.connect(lambda value: self.value.setText(f"{value} dB"))
        self.slider.sliderReleased.connect(
            lambda: self.volume_requested.emit(self.source, float(self.slider.value()))
        )
        layout.addWidget(self.slider)
        self.value = QLabel("-12 dB")
        self.value.setFixedWidth(55)
        layout.addWidget(self.value)
        self.mute = QPushButton("Mute")
        self.mute.setCheckable(True)
        self.mute.clicked.connect(self._toggle_mute)
        layout.addWidget(self.mute)

    def _toggle_mute(self, muted: bool) -> None:
        self.mute.setText("Unmute" if muted else "Mute")
        self.mute_requested.emit(self.source, muted)

    def set_enabled(self, enabled: bool) -> None:
        self.slider.setEnabled(enabled)
        self.mute.setEnabled(enabled)

    def set_audio_state(self, muted: bool, volume_db: float) -> None:
        self.slider.blockSignals(True)
        self.slider.setValue(round(volume_db))
        self.slider.blockSignals(False)
        self.value.setText(f"{round(volume_db)} dB")
        self.mute.blockSignals(True)
        self.mute.setChecked(muted)
        self.mute.setText("Unmute" if muted else "Mute")
        self.mute.blockSignals(False)


class Timeline(QPlainTextEdit):
    def __init__(self):
        super().__init__()
        self.setReadOnly(True)
        self.setObjectName("timeline")

    def add(self, text: str) -> None:
        self.appendPlainText(text)
