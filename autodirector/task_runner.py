from __future__ import annotations

from collections.abc import Callable
from typing import Any

from PySide6.QtCore import QObject, QRunnable, Signal


class TaskSignals(QObject):
    completed = Signal(int, object, object)


class BackgroundTask(QRunnable):
    def __init__(self, task_id: int, operation: Callable[[], Any]):
        super().__init__()
        self.task_id = task_id
        self.operation = operation
        self.signals = TaskSignals()

    def run(self) -> None:
        try:
            result = self.operation()
        except Exception as exc:  # noqa: BLE001 - task boundary forwards backend failures to Qt
            self.signals.completed.emit(self.task_id, None, exc)
        else:
            self.signals.completed.emit(self.task_id, result, None)
