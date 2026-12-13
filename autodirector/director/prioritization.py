class CreatorPrioritizer:
    def __init__(self, creator_order: list[str]):
        self.creator_order = tuple(creator_order)

    def choose(self, available: set[str]) -> str | None:
        return next((creator for creator in self.creator_order if creator in available), None)
