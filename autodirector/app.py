import os
import shutil
import sys
from pathlib import Path

from PySide6.QtWidgets import QApplication

from .config import AppConfig
from .logging_setup import configure_logging
from .main_window import MainWindow


def get_config_path() -> Path:
    if not getattr(sys, "frozen", False):
        return Path(__file__).resolve().parent.parent / "config.json"
    local_app_data = Path(
        os.environ.get(
            "LOCALAPPDATA",
            Path.home() / "AppData" / "Local",
        )
    )
    path = local_app_data / "VortexDQ" / "config.json"
    if path.exists():
        return path
    bundled_path = Path(getattr(sys, "_MEIPASS", Path(sys.executable).parent)) / "config.json"
    try:
        path.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(bundled_path, path)
    except OSError as exc:
        raise ValueError(f"Unable to initialize user configuration at {path}") from exc
    return path


def main():
    configure_logging()
    app = QApplication(sys.argv)
    app.setApplicationName("VortexDQ Studio")
    try:
        config = AppConfig.load(get_config_path())
    except ValueError as exc:
        print(f"Configuration error: {exc}", file=sys.stderr)
        raise SystemExit(2) from exc
    window = MainWindow(config)
    window.show()
    sys.exit(app.exec())
