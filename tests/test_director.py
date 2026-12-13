from autodirector.director import (
    CreatorPrioritizer,
    DecisionEngine,
    EventDetector,
    SceneSelector,
)


def test_feed_events_drive_rule_decisions_and_failover():
    detector = EventDetector()
    engine = DecisionEngine(
        CreatorPrioritizer(["Creator 01", "Creator 02", "Creator 03"]),
        SceneSelector({
            "Creator 01": "Solo 01",
            "Creator 02": "Solo 02",
        }, {"Solo 01", "Solo 02"}),
    )

    creator_two = detector.observe("Creator 02", "connected")
    assert creator_two is not None
    assert engine.update(creator_two).scene == "Solo 02"

    creator_one = detector.observe("Creator 01", "connected")
    assert creator_one is not None
    assert engine.update(creator_one).scene == "Solo 01"

    creator_one_offline = detector.observe("Creator 01", "reconnecting")
    assert creator_one_offline is not None
    decision = engine.update(creator_one_offline)
    assert decision.scene == "Solo 02"


def test_detector_emits_only_connection_state_transitions():
    detector = EventDetector()

    assert detector.observe("Creator 01", "connecting") is None
    assert detector.observe("Creator 01", "connected") is not None
    assert detector.observe("Creator 01", "connected") is None
    assert detector.observe("Creator 01", "reconnecting") is not None


def test_director_skips_missing_scene_rules():
    selector = SceneSelector({"Creator 01": "Not in OBS"}, {"Existing"})
    engine = DecisionEngine(CreatorPrioritizer(["Creator 01"]), selector)
    detector = EventDetector()

    assert engine.update(detector.observe("Creator 01", "connected")) is None
