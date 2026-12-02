"""Jobs declared in code, beside the handler that runs them."""

from __future__ import annotations

import logging
from collections.abc import Iterable
from dataclasses import dataclass

from .generated.protocol import (
    DeliveryModeClass,
    JobDeclarationNotifications,
    JobDeclarationResult,
    MissedRunClass,
    Mode,
    NotificationEvent,
    OverlapPolicy,
    Policy,
    RetryBackoff,
    RetryPolicy,
    Status,
)
from .generated.protocol import JobDeclaration as WireJobDeclaration

MAX_JOB_DECLARATIONS = 128
"""The most job declarations one announcement may carry. Tron rejects a larger announcement as a whole."""

# Response excerpts are a webhook-job setting runner jobs never use; Tron still validates the value, so the SDK sends
# Tron's own default.
_UNUSED_RESPONSE_EXCERPT_MAX_BYTES = 512

DECLARATIONS_NOT_SUPPORTED = "declarations not supported by this server"
"""The line logged, once per runner, when Tron does not take job declarations."""


@dataclass(frozen=True)
class Retries:
    """A declared job's retry policy: attempts per run, the wait between them, and which runner failures are retried.

    ``max_attempts`` counts the first attempt. The first wait is ``backoff_seconds`` and grows by ``backoff`` up to
    ``max_backoff_seconds``. No failure is retried unless named: ``on_err`` (the handler returned `Err`),
    ``on_accept_timeout`` (a delivery was not accepted in time), ``on_disconnect`` (the runner disconnected mid-run).
    Tron bounds every number; a value outside its bounds refuses the declaration as ``setting_out_of_range``.
    """

    max_attempts: int
    backoff: RetryBackoff
    backoff_seconds: int
    max_backoff_seconds: int
    on_err: bool = False
    on_accept_timeout: bool = False
    on_disconnect: bool = False

    def to_protocol(self) -> RetryPolicy:
        return RetryPolicy(
            backoff=self.backoff,
            backoff_seconds=self.backoff_seconds,
            max_attempts=self.max_attempts,
            max_backoff_seconds=self.max_backoff_seconds,
            on_accept_timeout=self.on_accept_timeout,
            on_disconnect=self.on_disconnect,
            on_err=self.on_err,
            # Webhook-only failures: Tron refuses a runner job's policy that names any of them.
            on_interrupted=False,
            on_network_error=False,
            on_retryable_status=False,
            on_timeout=False,
            record_response_excerpt=False,
            response_excerpt_max_bytes=_UNUSED_RESPONSE_EXCERPT_MAX_BYTES,
        )


@dataclass(frozen=True)
class SkipMissed:
    """A run due while no runner is available is skipped."""

    def to_protocol(self) -> MissedRunClass:
        return MissedRunClass(policy=Policy.SKIP)


@dataclass(frozen=True)
class DeferMissedUntilRunner:
    """A run due while no runner is available is held until one comes online, keeping at most ``limit`` of them."""

    limit: int

    def to_protocol(self) -> MissedRunClass:
        return MissedRunClass(policy=Policy.DEFERRED_UNTIL_RUNNER, limit=self.limit)


MissedRun = SkipMissed | DeferMissedUntilRunner
"""What to do when no runner is available at a scheduled time."""


@dataclass(frozen=True)
class OneRunner:
    """Each run goes to one connected runner."""

    def to_protocol(self) -> DeliveryModeClass:
        return DeliveryModeClass(mode=Mode.ONE_RUNNER)


@dataclass(frozen=True)
class EveryConnected:
    """Each run goes to every connected runner; it succeeds once ``minimum_success_count`` report `Ok` (None: all)."""

    minimum_success_count: int | None = None

    def to_protocol(self) -> DeliveryModeClass:
        return DeliveryModeClass(mode=Mode.EVERY_CONNECTED, minimum_success_count=self.minimum_success_count)


@dataclass(frozen=True)
class AtMost:
    """Each run goes to at most ``count`` runners."""

    count: int

    def to_protocol(self) -> DeliveryModeClass:
        return DeliveryModeClass(mode=Mode.ADVANCED_AT_MOST, count=self.count)


@dataclass(frozen=True)
class AtLeast:
    """Each run goes to at least ``count`` runners."""

    count: int

    def to_protocol(self) -> DeliveryModeClass:
        return DeliveryModeClass(mode=Mode.ADVANCED_AT_LEAST, count=self.count)


DeliveryMode = OneRunner | EveryConnected | AtMost | AtLeast
"""How many connected runners each run goes to."""


@dataclass(frozen=True)
class Notifications:
    """Which run outcomes notify and, while a failure, miss or late condition persists, how often (seconds) to repeat
    the notification (None: notify once). Who is notified is set on the job in Tron, never by the declaration."""

    events: tuple[NotificationEvent, ...]
    reminder_interval_seconds: int | None = None

    def __init__(self, events: Iterable[NotificationEvent], reminder_interval_seconds: int | None = None) -> None:
        # Frozen, so a caller's list is copied into a tuple through object.__setattr__.
        object.__setattr__(self, "events", tuple(events))
        object.__setattr__(self, "reminder_interval_seconds", reminder_interval_seconds)

    def to_protocol(self) -> JobDeclarationNotifications:
        return JobDeclarationNotifications(events=list(self.events), reminder_interval_seconds=self.reminder_interval_seconds)


@dataclass(frozen=True)
class JobDeclaration:
    """A scheduled job declared beside its handler (``runner.register(key, handler, job=...)``).

    Tron creates the job on the runner's announcement, keeps it matching the declaration on every reconnect, and marks
    it as managed by code. ``name`` is unique among the runner's declarations; ``cron`` has a seconds field
    (``"0 30 5 * * *"``). Every setting left as None takes Tron's default for a declared job: UTC, overlapping runs
    allowed, no retries, one runner per run, a missed run skipped, Tron's delivery timeout and lateness threshold, and
    the notification settings the job already has.
    """

    name: str
    cron: str
    time_zone: str | None = None
    """IANA time-zone name the cron expression is read in, such as ``Europe/Stockholm``."""
    overlap_policy: OverlapPolicy | None = None
    """What to do when an occurrence is due while an earlier run is still active."""
    retries: Retries | None = None
    missed_run: MissedRun | None = None
    delivery_mode: DeliveryMode | None = None
    delivery_timeout_seconds: int | None = None
    """Seconds a runner has to accept a delivery before it counts as failed to deliver."""
    lateness_threshold_seconds: int | None = None
    """Seconds after the scheduled time a result counts as late."""
    miss_grace_seconds: int | None = None
    """Seconds a missed start may still be dispatched, within the scheduler's window."""
    notifications: Notifications | None = None

    def to_protocol(self, handler_key: str) -> WireJobDeclaration:
        """The wire declaration for the handler registered under ``handler_key``."""
        return WireJobDeclaration(
            cron=self.cron,
            handler_key=handler_key,
            name=self.name,
            delivery_mode=None if self.delivery_mode is None else self.delivery_mode.to_protocol(),
            delivery_timeout_seconds=self.delivery_timeout_seconds,
            lateness_threshold_seconds=self.lateness_threshold_seconds,
            miss_grace_seconds=self.miss_grace_seconds,
            missed_run=None if self.missed_run is None else self.missed_run.to_protocol(),
            notifications=None if self.notifications is None else self.notifications.to_protocol(),
            overlap_policy=self.overlap_policy,
            retry_policy=None if self.retries is None else self.retries.to_protocol(),
            time_zone=self.time_zone,
        )


def log_result(logger: logging.Logger, result: JobDeclarationResult) -> None:
    """Logs what Tron did with one declaration: a refusal or conflict at warning, with its typed reason."""
    name = result.name
    outcome = result.outcome
    job = "-" if outcome.job_id is None else str(outcome.job_id)
    match outcome.status:
        case Status.APPLIED:
            logger.info("declared job %r applied (job %s)", name, job)
        case Status.UNCHANGED:
            logger.debug("declared job %r unchanged (job %s)", name, job)
        case Status.REFUSED:
            if outcome.reason is None:
                logger.warning("declared job %r refused without a reason", name)
            else:
                logger.warning("declared job %r refused: %s", name, outcome.reason.value)
        case Status.CONFLICT:
            if outcome.conflict is None:
                logger.warning("declared job %r conflicts with another live declaration; job %s is unchanged", name, job)
            else:
                pinned = outcome.conflict.pinned
                logger.warning(
                    "declared job %r conflicts with another live declaration; job %s keeps following %s (sdk %s, runner %s)",
                    name,
                    job,
                    pinned.declaration_hash,
                    pinned.sdk_version or "-",
                    pinned.runner_version or "-",
                )
        case _:
            # A newer Tron's outcome this SDK does not know: reported as sent, never a reason to drop the connection.
            logger.warning("declared job %r answered with an outcome this SDK does not know: %s (job %s)", name, outcome.status.value, job)
