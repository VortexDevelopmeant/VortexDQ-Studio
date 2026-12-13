class SceneSelector:
    def __init__(self, rules: dict[str, str], available_scenes: set[str] | None = None):
        self.rules = dict(rules)
        self.available_scenes = available_scenes

    def select(self, creator: str) -> str | None:
        scene = self.rules.get(creator)
        if scene is None:
            return None
        if self.available_scenes is not None and scene not in self.available_scenes:
            return None
        return scene
