from dataclasses import dataclass
from datetime import UTC, datetime


@dataclass(frozen=True)
class ProductionEvent:
    creator: str
    kind: str
    occurred_at: datetime


class EventClassifier:
    """Classifies feed lifecycle only; it does not claim to detect game events."""

    def classify(self, creator: str, feed_state: str) -> str | None:
        if feed_state == "connected":
            return "creator_available"
        if feed_state in {"error", "reconnecting", "disconnected"}:
            return "creator_unavailable"
        return None


class EventDetector:
    def __init__(self, classifier: EventClassifier | None = None):
        self.classifier = classifier or EventClassifier()
        self._states: dict[str, bool] = {}

    def observe(self, creator: str, feed_state: str) -> ProductionEvent | None:
        kind = self.classifier.classify(creator, feed_state)
        if kind is None:
            return None
        available = kind == "creator_available"
        previous = self._states.get(creator)
        self._states[creator] = available
        if previous is None and not available:
            return None
        if previous is available:
            return None
        return ProductionEvent(creator, kind, datetime.now(UTC))
