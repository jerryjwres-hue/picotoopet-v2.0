"""Task types whose authority belongs exclusively to a dedicated Core service."""

from .state_machine import InvalidTransitionError

PREPARED_PROJECT_TASK_TYPE = "production.prepared-director-project.v1"


def reject_generic_prepared_task(task_type: str) -> None:
    """No generic task create, lease, transition, retry, or visibility authority."""
    if task_type == PREPARED_PROJECT_TASK_TYPE:
        raise InvalidTransitionError("PREPARED_PROJECT_DEDICATED_AUTHORITY_REQUIRED")
