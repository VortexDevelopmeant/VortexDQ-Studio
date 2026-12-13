import argparse
import os
import sys
from pathlib import Path

from autodirector.app import main

if __name__ == "__main__":
    if sys.argv[1:2] == ["relay-token"]:
        from autodirector.creator_client import store_relay_token_main

        parser = argparse.ArgumentParser(
            prog="python -m autodirector relay-token",
            description="Store an out-of-band relay token in Windows Credential Manager.",
        )
        parser.add_argument("--client-id", required=True)
        arguments = parser.parse_args(sys.argv[2:])
        raise SystemExit(store_relay_token_main(arguments.client_id))
    if sys.argv[1:2] == ["relay-connect"]:
        from autodirector.app import get_config_path
        from autodirector.config import AppConfig, RemoteSessionConfig
        from autodirector.creator_client import relay_connect_main

        parser = argparse.ArgumentParser(
            prog="python -m autodirector relay-connect",
            description="Connect a VortexDQ client to the server-mediated relay.",
        )
        parser.add_argument("--config", type=Path, help="Studio JSON/YAML configuration file")
        parser.add_argument("--endpoint", help="WSS relay URL; defaults to config/environment")
        parser.add_argument("--client-id", help="Expected relay client_id; defaults to config/environment")
        parser.add_argument("--target", help="Optional destination client_id for the ready event")
        parser.add_argument("--name", required=True, help="Display name announced to the room")
        parser.add_argument(
            "--role",
            choices=("studio", "encoder"),
            default="encoder",
            help="Application role announced to the room",
        )
        arguments = parser.parse_args(sys.argv[2:])
        config_path = arguments.config or get_config_path()
        remote_config = RemoteSessionConfig()
        if config_path.is_file():
            try:
                remote_config = AppConfig.load(config_path).settings.remote_sessions
            except ValueError as exc:
                parser.error(str(exc))
        endpoint = (
            arguments.endpoint
            or os.getenv("VORTEXDQ_RELAY_URL")
            or remote_config.relay_endpoint
        )
        client_id = (
            arguments.client_id
            or os.getenv("VORTEXDQ_CLIENT_ID")
            or remote_config.client_id
        )
        target_client_id = (
            arguments.target
            or os.getenv("VORTEXDQ_TARGET_CLIENT_ID")
            or remote_config.target_client_id
        )
        raise SystemExit(relay_connect_main(
            endpoint,
            client_id,
            name=arguments.name,
            role=arguments.role,
            target_client_id=target_client_id,
        ))
    if sys.argv[1:2] == ["creator-join"]:
        raise SystemExit(
            "creator-join used the retired direct-host gateway; use relay-connect instead"
        )
    main()
