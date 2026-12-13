from __future__ import annotations

import ipaddress
import json
import os
import re
import tempfile
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

import yaml
from pydantic import (
    BaseModel,
    ConfigDict,
    Field,
    ValidationError,
    field_validator,
    model_validator,
)

_MEDIA_STREAM_NAME = re.compile(r"^[A-Za-z0-9_-]{1,64}$")


def media_read_stream_name(url: str) -> str | None:
    stream_ids = parse_qs(urlsplit(url).query, keep_blank_values=True).get("streamid", [])
    if not stream_ids:
        return None
    if len(stream_ids) != 1:
        raise ValueError("SRT URLs may contain only one streamid")
    parts = stream_ids[0].split(":")
    if (
        len(parts) != 3
        or parts[0] != "read"
        or parts[2] != "any"
        or not _MEDIA_STREAM_NAME.fullmatch(parts[1])
    ):
        raise ValueError(
            "Media SRT streamid must be read:<stream-name>:any; keep its token separate"
        )
    return parts[1]


class ObsConfig(BaseModel):
    model_config = ConfigDict(extra="forbid")

    host: str = "127.0.0.1"
    port: int = Field(default=4455, ge=1, le=65535)

    @field_validator("host")
    @classmethod
    def validate_loopback(cls, host: str) -> str:
        host = host.strip()
        if host.lower() == "localhost":
            return host
        try:
            if ipaddress.ip_address(host).is_loopback:
                return host
        except ValueError:
            pass
        raise ValueError("OBS WebSocket must use localhost or a loopback IP address")


class CreatorConfig(BaseModel):
    model_config = ConfigDict(extra="forbid")

    name: str = Field(min_length=1, max_length=80)
    audio_source: str = Field(min_length=1, max_length=128)
    source_name: str = Field(min_length=1, max_length=128)
    srt_url: str = ""
    width: int = Field(default=960, ge=160, le=3840)
    height: int = Field(default=540, ge=90, le=2160)
    fps: int = Field(default=15, ge=1, le=60)
    reconnect_max_seconds: int = Field(default=30, ge=1, le=300)

    @field_validator("srt_url")
    @classmethod
    def validate_srt_url(cls, value: str) -> str:
        value = value.strip()
        if not value:
            return value
        try:
            parsed = urlsplit(value)
            port = parsed.port
        except ValueError as exc:
            raise ValueError(f"Invalid SRT URL: {exc}") from exc
        if parsed.scheme.lower() != "srt" or not parsed.hostname or port is None:
            raise ValueError("SRT URL must use srt://host:port")
        if parsed.username or parsed.password:
            raise ValueError("SRT credentials belong in the Windows Credential Manager field")
        if not 1 <= port <= 65535:
            raise ValueError("SRT port must be between 1 and 65535")
        query = parse_qs(parsed.query)
        mode = query.get("mode", ["caller"])[0].lower()
        if mode != "caller":
            raise ValueError("SRT client connections must use caller mode")
        passphrases = query.get("passphrase", [])
        if len(passphrases) > 1:
            raise ValueError("SRT URL must contain at most one passphrase")
        stream_name = media_read_stream_name(value)
        if stream_name and passphrases:
            raise ValueError("MediaMTX SRT reads use a token, not an SRT passphrase")
        if passphrases and not 10 <= len(passphrases[0]) <= 79:
            raise ValueError("SRT passphrases must be between 10 and 79 characters")
        return value


class RemoteSessionConfig(BaseModel):
    model_config = ConfigDict(extra="forbid")

    relay_endpoint: str = "wss://status.vortexdq.com/relay"
    client_id: str = ""
    target_client_id: str = ""
    control_bind_host: str = "127.0.0.1"
    public_control_host: str = ""
    control_port: int = Field(default=9443, ge=1, le=65535)
    tls_certificate: Path | None = None
    tls_private_key: Path | None = None
    media_bind_host: str = "127.0.0.1"
    media_public_host: str = ""
    media_port_start: int = Field(default=12000, ge=1, le=65535)
    media_port_end: int = Field(default=12015, ge=1, le=65535)
    local_output_port_start: int = Field(default=30000, ge=1, le=65535)
    max_participants: int = Field(default=16, ge=1, le=128)

    @field_validator("relay_endpoint")
    @classmethod
    def validate_relay_endpoint(cls, value: str) -> str:
        value = value.strip()
        try:
            parsed = urlsplit(value)
            port = parsed.port
        except ValueError as exc:
            raise ValueError("Relay endpoint is invalid") from exc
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
            raise ValueError("Relay endpoint must be a WSS URL ending in /relay")
        return value

    @field_validator("client_id", "target_client_id")
    @classmethod
    def validate_client_id(cls, value: str) -> str:
        value = value.strip()
        if value and (
            len(value) > 128
            or not re.fullmatch(r"[A-Za-z0-9._:-]+", value)
        ):
            raise ValueError("Client IDs must contain 1–128 safe characters")
        return value

    @field_validator("control_bind_host", "media_bind_host")
    @classmethod
    def validate_bind_host(cls, value: str) -> str:
        value = value.strip()
        if value in {"0.0.0.0", "::", "localhost"}:
            return value
        try:
            ipaddress.ip_address(value)
        except ValueError as exc:
            raise ValueError("Bind host must be an IP address or localhost") from exc
        return value

    @field_validator("public_control_host", "media_public_host")
    @classmethod
    def validate_public_host(cls, value: str) -> str:
        value = value.strip()
        if not value:
            return value
        if any(character in value for character in "/?#@"):
            raise ValueError("Public host must not include a scheme, port, or path")
        try:
            ipaddress.ip_address(value.strip("[]"))
            return value.strip("[]")
        except ValueError:
            pass
        try:
            parsed = urlsplit(f"//{value}")
            if not parsed.hostname or parsed.port is not None or parsed.username:
                raise ValueError("Public host must be a hostname or IP address without a port")
            hostname = parsed.hostname.rstrip(".")
            labels = hostname.split(".")
            if (
                len(hostname) > 253
                or any(
                    not re.fullmatch(r"[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?", label)
                    for label in labels
                )
            ):
                raise ValueError("Public host must be a valid hostname or IP address")
        except ValueError as exc:
            raise ValueError("Public host must be a valid hostname or IP address") from exc
        return value

    @model_validator(mode="after")
    def validate_port_ranges(self) -> RemoteSessionConfig:
        if self.media_port_start > self.media_port_end:
            raise ValueError("Media port range start must not exceed its end")
        capacity = self.media_port_end - self.media_port_start + 1
        if capacity < self.max_participants:
            raise ValueError("Media port range must fit the configured participant limit")
        local_output_end = self.local_output_port_start + capacity - 1
        if local_output_end > 65535:
            raise ValueError("Local output port range exceeds 65535")
        if (
            self.local_output_port_start <= self.media_port_end
            and local_output_end >= self.media_port_start
        ):
            raise ValueError("Local output ports must not overlap remote SRT ports")
        if self.media_public_host:
            host = self.media_public_host.strip("[]")
            try:
                public_media_is_loopback = ipaddress.ip_address(host).is_loopback
            except ValueError:
                public_media_is_loopback = host.lower() == "localhost"
            if public_media_is_loopback:
                raise ValueError("media_public_host must be reachable by remote creators")
            if self.media_bind_host.lower() == "localhost":
                raise ValueError("Remote SRT media must not bind to localhost")
            try:
                media_bind_is_loopback = ipaddress.ip_address(self.media_bind_host).is_loopback
            except ValueError:
                media_bind_is_loopback = False
            if media_bind_is_loopback:
                raise ValueError("Remote SRT media must not bind to a loopback address")
        return self

    @staticmethod
    def format_host(host: str) -> str:
        return f"[{host}]" if ":" in host and not host.startswith("[") else host


class AppSettings(BaseModel):
    model_config = ConfigDict(extra="forbid")

    workspace: str = Field(default="Primary Broadcast", min_length=1, max_length=100)
    obs: ObsConfig = Field(default_factory=ObsConfig)
    creators: list[CreatorConfig] = Field(min_length=3, max_length=32)
    layouts: dict[str, str] = Field(default_factory=dict)
    director_rules: dict[str, str] = Field(default_factory=dict)
    remote_sessions: RemoteSessionConfig = Field(default_factory=RemoteSessionConfig)
    database_path: Path | None = None

    @model_validator(mode="after")
    def validate_creators(self) -> AppSettings:
        names = [creator.name.casefold() for creator in self.creators]
        if len(set(names)) != len(names):
            raise ValueError("Creator names must be unique")
        unknown_director_creators = set(self.director_rules) - {
            creator.name for creator in self.creators
        }
        if unknown_director_creators:
            raise ValueError("Director rules may only refer to configured creator names")
        credentials = [
            parse_qs(urlsplit(creator.srt_url).query).get("passphrase", [""])[0]
            for creator in self.creators
            if creator.srt_url
        ]
        credentials = [credential for credential in credentials if credential]
        if len(set(credentials)) != len(credentials):
            raise ValueError("Each configured creator feed must have a unique SRT passphrase")
        return self


class AppConfig:
    def __init__(self, path: Path, settings: AppSettings):
        self.path = path
        self.settings = settings

    @classmethod
    def load(cls, path: Path) -> AppConfig:
        try:
            contents = path.read_text(encoding="utf-8")
        except OSError as exc:
            raise ValueError(f"Unable to read configuration {path}: {exc}") from exc
        try:
            parsed = yaml.safe_load(contents)
        except yaml.YAMLError as exc:
            raise ValueError(f"Unable to parse configuration {path}: invalid YAML") from exc
        try:
            settings = AppSettings.model_validate(parsed)
        except ValidationError as exc:
            errors = "; ".join(
                item["msg"] for item in exc.errors(include_input=False)
            )
            raise ValueError(f"Invalid configuration {path}: {errors}") from exc
        return cls(path, settings)

    @property
    def obs(self) -> ObsConfig:
        return self.settings.obs

    @property
    def creators(self) -> list[CreatorConfig]:
        return self.settings.creators

    @property
    def workspace(self) -> str:
        return self.settings.workspace

    @property
    def layouts(self) -> dict[str, str]:
        return self.settings.layouts

    @property
    def database_path(self) -> Path:
        if self.settings.database_path:
            return self.settings.database_path
        return Path.home() / "AppData" / "Local" / "VortexDQ" / "events.sqlite3"

    def save_creator_feed(self, index: int, srt_url: str) -> None:
        if not 0 <= index < len(self.settings.creators):
            raise IndexError("Creator index is out of range")
        if "passphrase" in parse_qs(urlsplit(srt_url).query):
            raise ValueError("SRT passphrases must be stored in Windows Credential Manager, not config")
        creators = [creator.model_dump(mode="json") for creator in self.settings.creators]
        creators[index]["srt_url"] = srt_url
        updated = self.settings.model_dump(mode="json", exclude_none=True)
        updated["creators"] = creators
        validated = AppSettings.model_validate(updated)
        contents = json.dumps(validated.model_dump(mode="json", exclude_none=True), indent=2)
        temporary_path = None
        try:
            with tempfile.NamedTemporaryFile(
                mode="w",
                encoding="utf-8",
                dir=self.path.parent,
                prefix=f"{self.path.name}.",
                suffix=".tmp",
                delete=False,
            ) as temporary:
                temporary_path = Path(temporary.name)
                temporary.write(contents)
                temporary.flush()
                os.fsync(temporary.fileno())
            os.replace(temporary_path, self.path)
        except OSError:
            if temporary_path and temporary_path.exists():
                temporary_path.unlink()
            raise
        self.settings = validated
