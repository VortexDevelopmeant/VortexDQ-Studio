import sys

from autodirector.app import get_config_path


def test_frozen_app_copies_bundled_config_to_local_app_data(tmp_path, monkeypatch):
    bundle = tmp_path / "bundle"
    bundle.mkdir()
    (bundle / "config.json").write_text('{"workspace":"Bundled"}', encoding="utf-8")
    user_data = tmp_path / "local"
    monkeypatch.setattr(sys, "frozen", True, raising=False)
    monkeypatch.setattr(sys, "_MEIPASS", str(bundle), raising=False)
    monkeypatch.setenv("LOCALAPPDATA", str(user_data))

    path = get_config_path()

    assert path == user_data / "VortexDQ" / "config.json"
    assert path.read_text(encoding="utf-8") == '{"workspace":"Bundled"}'


def test_frozen_app_preserves_existing_user_config(tmp_path, monkeypatch):
    bundle = tmp_path / "bundle"
    bundle.mkdir()
    (bundle / "config.json").write_text('{"workspace":"Bundled"}', encoding="utf-8")
    user_data = tmp_path / "local"
    existing = user_data / "VortexDQ" / "config.json"
    existing.parent.mkdir(parents=True)
    existing.write_text('{"workspace":"User"}', encoding="utf-8")
    monkeypatch.setattr(sys, "frozen", True, raising=False)
    monkeypatch.setattr(sys, "_MEIPASS", str(bundle), raising=False)
    monkeypatch.setenv("LOCALAPPDATA", str(user_data))

    assert get_config_path() == existing
    assert existing.read_text(encoding="utf-8") == '{"workspace":"User"}'
