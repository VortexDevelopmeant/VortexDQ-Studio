import os

import keyring

OBS_CREDENTIAL_SERVICE = "VortexDQ Studio OBS WebSocket"
SRT_CREDENTIAL_SERVICE = "VortexDQ Studio SRT Feeds"
RELAY_CREDENTIAL_SERVICE = "VortexDQ Studio Relay Tokens"
MEDIA_READ_TOKEN_SERVICE = "VortexDQ Studio Media Read Tokens"
MEDIA_PUBLISH_TOKEN_SERVICE = "VortexDQ Studio Media Publish Tokens"


def _windows_credential_backend() -> None:
    try:
        from keyring.backends.Windows import WinVaultKeyring
    except ImportError as exc:
        raise RuntimeError("Windows Credential Manager is unavailable") from exc
    if not isinstance(keyring.get_keyring(), WinVaultKeyring):
        raise RuntimeError("Keyring is not using Windows Credential Manager")  # noqa: TRY004


def get_credential(service: str, account: str) -> str | None:
    _windows_credential_backend()
    try:
        return keyring.get_password(service, account)
    except keyring.errors.KeyringError as exc:
        raise RuntimeError("Unable to read Windows Credential Manager") from exc


def set_credential(service: str, account: str, secret: str) -> None:
    _windows_credential_backend()
    try:
        keyring.set_password(service, account, secret)
    except keyring.errors.KeyringError as exc:
        raise RuntimeError("Unable to write Windows Credential Manager") from exc


def delete_credential(service: str, account: str) -> None:
    _windows_credential_backend()
    try:
        keyring.delete_password(service, account)
    except keyring.errors.PasswordDeleteError:
        return
    except keyring.errors.KeyringError as exc:
        raise RuntimeError("Unable to update Windows Credential Manager") from exc


def get_relay_token(client_id: str) -> str | None:
    environment_token = os.getenv("VORTEXDQ_RELAY_TOKEN", "").strip()
    try:
        stored_token = get_credential(RELAY_CREDENTIAL_SERVICE, client_id)
    except RuntimeError:
        if environment_token:
            return environment_token
        raise
    return stored_token or environment_token or None
