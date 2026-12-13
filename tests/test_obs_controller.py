import base64
from types import SimpleNamespace

import pytest

from autodirector.config import ObsConfig
from autodirector.obs_controller import ObsController


class FakeObs:
    def __init__(self):
        self.calls = []

    def get_scene_list(self):
        return SimpleNamespace(
            scenes=[SimpleNamespace(scene_name="Program", scene_index=0)]
        )

    def get_scene_item_list(self, name):
        return SimpleNamespace(scene_items=[
            SimpleNamespace(source_name="Creator A", scene_item_id=10, scene_item_enabled=True),
            SimpleNamespace(source_name="Creator B", scene_item_id=11, scene_item_enabled=False),
        ])

    def set_scene_item_enabled(self, **kwargs):
        self.calls.append(("set_scene_item_enabled", kwargs))

    def set_current_program_scene(self, **kwargs):
        self.calls.append(("set_current_program_scene", kwargs))

    def set_input_mute(self, **kwargs):
        self.calls.append(("set_input_mute", kwargs))

    def set_input_volume(self, **kwargs):
        self.calls.append(("set_input_volume", kwargs))

    def set_input_settings(self, **kwargs):
        self.calls.append(("set_input_settings", kwargs))

    def get_input_mute(self, **kwargs):
        return SimpleNamespace(input_muted=True)

    def get_input_volume(self, **kwargs):
        return SimpleNamespace(input_volume_db=-8.0)

    def get_source_screenshot(self, **kwargs):
        return SimpleNamespace(image_data=base64.b64encode(b"jpeg").decode())


@pytest.fixture
def controller():
    result = ObsController(ObsConfig(host="127.0.0.1", port=4455))
    result._client = FakeObs()
    return result


def test_scene_switch_and_audio_controls_are_forwarded(controller):
    controller.set_scene("Program")
    controller.set_input_mute("Mic", True)
    controller.set_input_volume("Mic", -10)

    assert controller._client.calls == [
        ("set_current_program_scene", {"name": "Program"}),
        ("set_input_mute", {"name": "Mic", "muted": True}),
        ("set_input_volume", {"name": "Mic", "vol_db": -10}),
    ]


def test_manual_creator_selection_disables_other_creator_source(controller):
    controller.select_creator("Program", "Creator B", ["Creator A", "Creator B"])

    assert controller._client.calls == [
        ("set_scene_item_enabled", {"scene_name": "Program", "item_id": 10, "enabled": False}),
        ("set_scene_item_enabled", {"scene_name": "Program", "item_id": 11, "enabled": True}),
    ]


def test_missing_creator_source_is_reported(controller):
    with pytest.raises(RuntimeError, match="not in scene"):
        controller.set_scene_item("Program", "Missing", True)


def test_program_preview_decodes_obs_screenshot(controller):
    assert controller.get_program_preview("Program") == b"jpeg"


def test_audio_state_is_read_from_obs(controller):
    assert controller.get_input_audio_state("Mic") == {"muted": True, "volume_db": -8.0}


def test_remote_feed_assignment_updates_only_the_local_obs_input(controller):
    controller.set_media_source_url("Creator Input", "udp://127.0.0.1:30000")

    assert controller._client.calls == [
        (
            "set_input_settings",
            {
                "name": "Creator Input",
                "settings": {
                    "input": "udp://127.0.0.1:30000",
                    "is_local_file": False,
                },
                "overlay": True,
            },
        )
    ]


@pytest.mark.parametrize("host", ["8.8.8.8", "obs.example.com"])
def test_controller_rejects_non_local_obs_hosts(host):
    with pytest.raises(ValueError, match="loopback"):
        ObsController(ObsConfig.model_construct(host=host, port=4455))
