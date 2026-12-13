from __future__ import annotations

import base64
import ipaddress
import threading
from typing import Any

import structlog

from .config import ObsConfig
from .credentials import OBS_CREDENTIAL_SERVICE, get_credential, set_credential

logger = structlog.get_logger(__name__)


def _validate_local_host(host: str) -> None:
    if host.lower() == "localhost":
        return
    try:
        if ipaddress.ip_address(host).is_loopback:
            return
    except ValueError:
        pass
    raise ValueError("OBS WebSocket must use localhost or a loopback IP address")


class ObsController:
    """Thread-safe OBS WebSocket v5 client constrained to local hosts."""

    def __init__(self, config: ObsConfig):
        _validate_local_host(config.host)
        self.host = config.host
        self.port = config.port
        self._account = f"{self.host}:{self.port}"
        self._client: Any | None = None
        self._lock = threading.RLock()

    def reconfigure(self, config: ObsConfig) -> None:
        _validate_local_host(config.host)
        with self._lock:
            self.disconnect()
            self.host = config.host
            self.port = config.port
            self._account = f"{self.host}:{self.port}"

    def connect(self, password: str | None = None) -> None:
        from obsws_python import ReqClient

        with self._lock:
            self.disconnect()
            stored_password = password
            if password:
                set_credential(OBS_CREDENTIAL_SERVICE, self._account, password)
            elif stored_password is None:
                stored_password = get_credential(OBS_CREDENTIAL_SERVICE, self._account) or ""
            try:
                client = ReqClient(
                    host=self.host,
                    port=self.port,
                    password=stored_password or "",
                    timeout=3,
                )
                client.get_version()
            except Exception:
                logger.warning("obs_connection_failed", host=self.host, port=self.port)
                raise
            self._client = client
            logger.info("obs_connected", host=self.host, port=self.port)

    def disconnect(self) -> None:
        with self._lock:
            client = self._client
            self._client = None
            if client is not None:
                client.disconnect()
                logger.info("obs_disconnected", host=self.host, port=self.port)

    def connected(self) -> bool:
        with self._lock:
            return self._client is not None

    def call(self, request_name: str, **kwargs: Any) -> Any:
        with self._lock:
            if self._client is None:
                raise RuntimeError("OBS is not connected")
            method = getattr(self._client, request_name, None)
            if method is None:
                raise RuntimeError(f"OBS operation is unavailable: {request_name}")
            try:
                return method(**kwargs)
            except Exception as exc:
                logger.warning(
                    "obs_request_failed",
                    request=request_name,
                    error_type=type(exc).__name__,
                )
                raise RuntimeError(
                    f"OBS request failed ({type(exc).__name__})"
                ) from exc

    @staticmethod
    def _field(value: Any, name: str, default: Any = None) -> Any:
        if isinstance(value, dict):
            return value.get(name, default)
        return getattr(value, name, default)

    def get_scenes(self) -> list[str]:
        result = self.call("get_scene_list")
        scenes = self._field(result, "scenes", [])
        return [
            str(self._field(scene, "scene_name", self._field(scene, "sceneName", "")))
            for scene in scenes
        ]

    def get_status(self) -> dict[str, Any]:
        scene = self.call("get_current_program_scene")
        streaming = self.call("get_stream_status")
        recording = self.call("get_record_status")
        return {
            "scene": self._field(scene, "current_program_scene_name", "Unknown"),
            "streaming": bool(self._field(streaming, "output_active", False)),
            "recording": bool(self._field(recording, "output_active", False)),
            "stream_duration_ms": self._field(streaming, "output_duration", None),
        }

    def get_scene_items(self, scene_name: str) -> list[dict[str, Any]]:
        result = self.call("get_scene_item_list", name=scene_name)
        items = self._field(result, "scene_items", [])
        return [
            {
                "source_name": self._field(item, "source_name", ""),
                "item_id": self._field(item, "scene_item_id"),
                "enabled": bool(self._field(item, "scene_item_enabled", False)),
            }
            for item in items
        ]

    def set_scene_item(self, scene_name: str, source_name: str, enabled: bool) -> None:
        matches = [
            item for item in self.get_scene_items(scene_name)
            if item["source_name"] == source_name
        ]
        if not matches:
            raise RuntimeError(f"OBS source '{source_name}' is not in scene '{scene_name}'")
        for item in matches:
            self.call(
                "set_scene_item_enabled",
                scene_name=scene_name,
                item_id=item["item_id"],
                enabled=enabled,
            )

    def select_creator(
        self,
        scene_name: str,
        source_name: str,
        creator_source_names: list[str],
    ) -> None:
        items = self.get_scene_items(scene_name)
        target = [item for item in items if item["source_name"] == source_name]
        if not target:
            raise RuntimeError(f"OBS source '{source_name}' is not in scene '{scene_name}'")
        creator_sources = set(creator_source_names)
        for item in items:
            if item["source_name"] in creator_sources or item["source_name"] == source_name:
                self.call(
                    "set_scene_item_enabled",
                    scene_name=scene_name,
                    item_id=item["item_id"],
                    enabled=item["source_name"] == source_name,
                )

    def get_program_preview(self, scene_name: str, width: int = 640, height: int = 360) -> bytes:
        result = self.call(
            "get_source_screenshot",
            name=scene_name,
            img_format="jpg",
            width=width,
            height=height,
            quality=55,
        )
        image_data = self._field(result, "image_data", "")
        if "," in image_data:
            image_data = image_data.split(",", 1)[1]
        if not image_data:
            raise RuntimeError("OBS returned an empty program preview")
        return base64.b64decode(image_data, validate=True)

    def set_scene(self, name: str) -> None:
        self.call("set_current_program_scene", name=name)

    def start_stream(self) -> None:
        self.call("start_stream")

    def stop_stream(self) -> None:
        self.call("stop_stream")

    def start_record(self) -> None:
        self.call("start_record")

    def stop_record(self) -> None:
        self.call("stop_record")

    def set_input_mute(self, input_name: str, muted: bool) -> None:
        self.call("set_input_mute", name=input_name, muted=muted)

    def set_input_volume(self, input_name: str, volume_db: float) -> None:
        self.call("set_input_volume", name=input_name, vol_db=volume_db)

    def set_media_source_url(self, input_name: str, url: str) -> None:
        self.call(
            "set_input_settings",
            name=input_name,
            settings={"input": url, "is_local_file": False},
            overlay=True,
        )

    def get_input_audio_state(self, input_name: str) -> dict[str, Any]:
        muted = self.call("get_input_mute", name=input_name)
        volume = self.call("get_input_volume", name=input_name)
        return {
            "muted": bool(self._field(muted, "input_muted", False)),
            "volume_db": float(self._field(volume, "input_volume_db", 0.0)),
        }
