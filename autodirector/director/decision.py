from dataclasses import dataclass

from .events import ProductionEvent
from .prioritization import CreatorPrioritizer
from .scene_selection import SceneSelector


@dataclass(frozen=True)
class ProductionDecision:
    creator: str
    scene: str
    reason: str


class DecisionEngine:
    def __init__(self, prioritizer: CreatorPrioritizer, selector: SceneSelector):
        self.prioritizer = prioritizer
        self.selector = selector
        self.available: set[str] = set()

    def update(self, event: ProductionEvent) -> ProductionDecision | None:
        if event.kind == "creator_available":
            self.available.add(event.creator)
        elif event.kind == "creator_unavailable":
            self.available.discard(event.creator)
        else:
            return None
        return self.current_decision()

    def current_decision(self) -> ProductionDecision | None:
        mapped = {creator for creator in self.available if self.selector.select(creator) is not None}
        selected = self.prioritizer.choose(mapped)
        if selected is None:
            return None
        scene = self.selector.select(selected)
        if scene is None:
            return None
        return ProductionDecision(
            creator=selected,
            scene=scene,
            reason=f"{selected} is the highest-priority available creator",
        )

    def set_available_scenes(self, scenes: set[str]) -> None:
        self.selector.available_scenes = set(scenes)
