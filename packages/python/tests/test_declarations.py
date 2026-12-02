"""Jobs declared beside their handlers: what is announced, how Tron's per-job answers are surfaced, and the fallback for
a Tron that does not take declarations."""

from __future__ import annotations

import asyncio
import logging
import re
from pathlib import Path
from typing import Any
from uuid import UUID, uuid4

import pytest
from websockets.asyncio.server import ServerConnection

from tron_runner import (
    MAX_JOB_DECLARATIONS,
    AnnouncementRejectedError,
    AtLeast,
    AtMost,
    DeferMissedUntilRunner,
    EveryConnected,
    FileSecretStore,
    JobDeclaration,
    JobDeclarationRefusal,
    JobDeclarationResult,
    NotificationEvent,
    Notifications,
    OneRunner,
    OverlapPolicy,
    Retries,
    RetryBackoff,
    Runner,
    SkipMissed,
)
from tron_runner.generated import protocol

from .fake_tron import FakeTron, RunnerFrame, accepted, announced, protocol_error, report_recorded, work
from .test_runner import SECRET, handler_ok, reports, run

NOT_SUPPORTED = "declarations not supported by this server"


def result(name: str, status: protocol.Status, *, reason: JobDeclarationRefusal | None = None) -> JobDeclarationResult:
    job_id = None if status == protocol.Status.REFUSED else uuid4()
    return JobDeclarationResult(name=name, outcome=protocol.JobDeclarationOutcome(status=status, job_id=job_id, reason=reason))


def serve_deliveries(tron: FakeTron, handler_keys: list[str]) -> dict[str, UUID]:
    """After the first announcement, push one delivery per handler key and answer its accept and report."""
    deliveries = {key: uuid4() for key in handler_keys}

    async def on_announced(connection: ServerConnection, number: int) -> None:
        if number == 1:
            for key, delivery_id in deliveries.items():
                await connection.send(work(delivery_id, handler_key=key))

    async def on_frame(connection: ServerConnection, received: RunnerFrame) -> None:
        if isinstance(received, protocol.AcceptFrame):
            await connection.send(accepted(received.delivery_id, SECRET))
        elif isinstance(received, protocol.ReportFrame):
            await connection.send(report_recorded(received.delivery_id))

    tron.on_announced = on_announced
    tron.on_frame = on_frame
    return deliveries


async def until_reported(tron: FakeTron, count: int) -> None:
    while len(reports(tron)) < count:
        await asyncio.sleep(0.01)


def drop_first_connection_after_reports(tron: FakeTron, count: int) -> None:
    """Close the first connection once `count` reports arrived, so the runner reconnects and announces again.

    The wait runs beside the fake's read loop (which must keep reading the accepts and reports it waits for)."""
    original = tron.on_announced
    assert original is not None
    closers: set[asyncio.Task[None]] = set()

    async def close_later(connection: ServerConnection) -> None:
        await until_reported(tron, count)
        await connection.close()

    async def on_announced(connection: ServerConnection, number: int) -> None:
        await original(connection, number)
        if number == 1:
            task = asyncio.create_task(close_later(connection))
            closers.add(task)
            task.add_done_callback(closers.discard)

    tron.on_announced = on_announced


def messages(caplog: pytest.LogCaptureFixture, level: int) -> list[str]:
    return [record.getMessage() for record in caplog.records if record.name == "tron_runner" and record.levelno == level]


def test_a_declaration_with_only_name_and_cron_leaves_every_setting_to_tron() -> None:
    wire = JobDeclaration("nightly", "0 30 5 * * *").to_protocol("send-report").to_dict()
    assert wire == {"name": "nightly", "handler_key": "send-report", "cron": "0 30 5 * * *"}


def test_every_setting_is_sent_under_the_protocol_field_names() -> None:
    declaration = JobDeclaration(
        "nightly",
        "0 30 5 * * *",
        time_zone="Europe/Stockholm",
        overlap_policy=OverlapPolicy.QUEUE_ONE,
        retries=Retries(3, RetryBackoff.EXPONENTIAL, 5, 60, on_err=True, on_disconnect=True),
        missed_run=DeferMissedUntilRunner(limit=2),
        delivery_mode=EveryConnected(minimum_success_count=1),
        delivery_timeout_seconds=45,
        lateness_threshold_seconds=120,
        miss_grace_seconds=30,
        notifications=Notifications([NotificationEvent.FAILED, NotificationEvent.RECOVERED], reminder_interval_seconds=3600),
    )
    assert declaration.to_protocol("send-report").to_dict() == {
        "name": "nightly",
        "handler_key": "send-report",
        "cron": "0 30 5 * * *",
        "time_zone": "Europe/Stockholm",
        "overlap_policy": "queue_one",
        "retry_policy": {
            "max_attempts": 3,
            "backoff": "exponential",
            "backoff_seconds": 5,
            "max_backoff_seconds": 60,
            "on_err": True,
            "on_accept_timeout": False,
            "on_disconnect": True,
            "on_network_error": False,
            "on_timeout": False,
            "on_retryable_status": False,
            "on_interrupted": False,
            "record_response_excerpt": False,
            "response_excerpt_max_bytes": 512,
        },
        "missed_run": {"policy": "deferred_until_runner", "limit": 2},
        "delivery_mode": {"mode": "every_connected", "minimum_success_count": 1},
        "delivery_timeout_seconds": 45,
        "lateness_threshold_seconds": 120,
        "miss_grace_seconds": 30,
        "notifications": {"events": ["failed", "recovered"], "reminder_interval_seconds": 3600},
    }


def test_delivery_modes_and_missed_runs_carry_only_their_own_fields() -> None:
    assert OneRunner().to_protocol().to_dict() == {"mode": "one_runner"}
    assert AtMost(2).to_protocol().to_dict() == {"mode": "advanced_at_most", "count": 2}
    assert AtLeast(3).to_protocol().to_dict() == {"mode": "advanced_at_least", "count": 3}
    assert EveryConnected().to_protocol().to_dict() == {"mode": "every_connected"}
    assert SkipMissed().to_protocol().to_dict() == {"policy": "skip"}


def test_declarations_are_announced_on_every_connection_and_each_answer_is_logged_and_passed_on(
    tmp_path: Path, caplog: pytest.LogCaptureFixture
) -> None:
    caplog.set_level(logging.DEBUG, logger="tron_runner")

    async def scenario() -> None:
        async with FakeTron() as tron:
            tron.answer_announcement = lambda _: announced(
                [
                    result("nightly", protocol.Status.APPLIED),
                    result("bad-zone", protocol.Status.REFUSED, reason=JobDeclarationRefusal.UNKNOWN_TIME_ZONE),
                ]
            )
            deliveries = serve_deliveries(tron, ["send-report", "bad-zone-handler", "ad-hoc"])

            drop_first_connection_after_reports(tron, 3)

            declared: list[JobDeclarationResult] = []
            runner = Runner(tron.url, "good", secret_store=FileSecretStore(tmp_path), on_job_declared=declared.append)
            runner.register("send-report", handler_ok, job=JobDeclaration("nightly", "0 30 5 * * *", time_zone="Europe/Stockholm"))

            @runner.handler("bad-zone-handler", job=JobDeclaration("bad-zone", "0 * * * * *", time_zone="Mars/Olympus"))
            async def bad_zone(delivery: Any) -> Any:
                return await handler_ok(delivery)

            runner.register("ad-hoc", handler_ok)

            async with runner:
                while tron.connections < 2 or len(tron.announcements) < 2:
                    await asyncio.sleep(0.01)

            # Both connections carry the declarations, with the handler key each was registered beside.
            for raw in tron.raw_announcements[:2]:
                assert raw["handler_keys"] == ["send-report", "bad-zone-handler", "ad-hoc"]
                assert raw["jobs"] == [
                    {"name": "nightly", "handler_key": "send-report", "cron": "0 30 5 * * *", "time_zone": "Europe/Stockholm"},
                    {"name": "bad-zone", "handler_key": "bad-zone-handler", "cron": "0 * * * * *", "time_zone": "Mars/Olympus"},
                ]
            # A refused declaration stops nothing: every handler, the refused one's included, was served.
            assert {report.delivery_id for report in reports(tron)} == set(deliveries.values())
            assert all(report.outcome.ok is not None for report in reports(tron))
            assert [item.name for item in declared] == ["nightly", "bad-zone", "nightly", "bad-zone"]

    run(scenario)
    warnings = messages(caplog, logging.WARNING)
    assert warnings == ["declared job 'bad-zone' refused: unknown_time_zone"] * 2
    assert sum("declared job 'nightly' applied" in line for line in messages(caplog, logging.INFO)) == 2
    assert NOT_SUPPORTED not in " ".join(warnings)


def test_an_outcome_or_refusal_reason_this_sdk_does_not_know_is_passed_on_as_sent_and_the_runner_still_serves(
    tmp_path: Path, caplog: pytest.LogCaptureFixture
) -> None:
    caplog.set_level(logging.DEBUG, logger="tron_runner")
    unknown_status = protocol.Status("superseded_by_a_newer_tron")
    unknown_reason = JobDeclarationRefusal("refused_by_a_newer_tron")

    async def scenario() -> None:
        async with FakeTron() as tron:
            tron.answer_announcement = lambda _: announced(
                [
                    result("nightly", unknown_status),
                    result("hourly", protocol.Status.REFUSED, reason=unknown_reason),
                ]
            )
            deliveries = serve_deliveries(tron, ["send-report"])
            declared: list[JobDeclarationResult] = []
            runner = Runner(tron.url, "good", secret_store=FileSecretStore(tmp_path), on_job_declared=declared.append)
            runner.register("send-report", handler_ok, job=JobDeclaration("nightly", "0 30 5 * * *"))
            runner.register("cleanup", handler_ok, job=JobDeclaration("hourly", "0 0 * * * *"))

            async with runner:
                await until_reported(tron, 1)

            assert tron.connections == 1
            assert {report.delivery_id for report in reports(tron)} == set(deliveries.values())
            assert [item.name for item in declared] == ["nightly", "hourly"]
            assert declared[0].outcome.status.value == "superseded_by_a_newer_tron"
            assert declared[0].outcome.status not in set(protocol.Status)
            assert declared[1].outcome.reason is not None and declared[1].outcome.reason.value == "refused_by_a_newer_tron"
            warnings = messages(caplog, logging.WARNING)
            assert any("'nightly' answered with an outcome this SDK does not know: superseded_by_a_newer_tron" in m for m in warnings)
            assert any("'hourly' refused: refused_by_a_newer_tron" in m for m in warnings)

    run(scenario)


def test_a_runner_without_declarations_announces_no_jobs_field(tmp_path: Path, caplog: pytest.LogCaptureFixture) -> None:
    async def scenario() -> None:
        async with FakeTron() as tron:
            runner = Runner(tron.url, "good", secret_store=FileSecretStore(tmp_path))
            runner.register("backup", handler_ok)
            async with runner:
                pass
            assert "jobs" not in tron.raw_announcements[0]

    run(scenario)
    assert messages(caplog, logging.WARNING) == []


def test_a_tron_that_cannot_read_declarations_is_reported_once_and_every_handler_is_still_served(
    tmp_path: Path, caplog: pytest.LogCaptureFixture
) -> None:
    async def scenario() -> None:
        async with FakeTron() as tron:
            # What a Tron without declaration support answers: it cannot decode `jobs` in the announcement.
            tron.answer_announcement = lambda announcement: (
                protocol_error(protocol.ProtocolViolation.MALFORMED_MESSAGE) if announcement.jobs is not None else announced()
            )
            deliveries = serve_deliveries(tron, ["send-report", "ad-hoc"])
            drop_first_connection_after_reports(tron, 2)
            declared: list[JobDeclarationResult] = []
            runner = Runner(tron.url, "good", secret_store=FileSecretStore(tmp_path), on_job_declared=declared.append)
            runner.register("send-report", handler_ok, job=JobDeclaration("nightly", "0 30 5 * * *"))
            runner.register("ad-hoc", handler_ok)
            async with runner:
                while tron.connections < 2 or len(tron.announcements) < 4:
                    await asyncio.sleep(0.01)

            # Each connection: the announcement with jobs, then the same one without them, on the same connection.
            assert ["jobs" in raw for raw in tron.raw_announcements[:4]] == [True, False, True, False]
            assert tron.raw_announcements[1]["handler_keys"] == ["send-report", "ad-hoc"]
            assert {report.delivery_id for report in reports(tron)} == set(deliveries.values())
            assert declared == []

    run(scenario)
    assert messages(caplog, logging.WARNING) == [NOT_SUPPORTED]


def test_a_tron_that_announces_without_answering_the_jobs_is_reported_as_not_supporting_them(
    tmp_path: Path, caplog: pytest.LogCaptureFixture
) -> None:
    async def scenario() -> None:
        async with FakeTron() as tron:
            runner = Runner(tron.url, "good", secret_store=FileSecretStore(tmp_path))
            runner.register("send-report", handler_ok, job=JobDeclaration("nightly", "0 30 5 * * *"))
            async with runner:
                pass
            assert len(tron.announcements) == 1

    run(scenario)
    assert messages(caplog, logging.WARNING) == [NOT_SUPPORTED]


def test_a_malformed_message_answer_without_declarations_is_still_an_announcement_rejection(tmp_path: Path) -> None:
    async def scenario() -> None:
        async with FakeTron() as tron:
            tron.answer_announcement = lambda _: protocol_error(protocol.ProtocolViolation.MALFORMED_MESSAGE)
            runner = Runner(tron.url, "good", secret_store=FileSecretStore(tmp_path))
            runner.register("backup", handler_ok)
            with pytest.raises(AnnouncementRejectedError) as raised:
                await runner.start()
            assert raised.value.violation == protocol.ProtocolViolation.MALFORMED_MESSAGE
            assert len(tron.announcements) == 1

    run(scenario)


def test_more_declarations_than_tron_takes_is_refused_at_registration(tmp_path: Path) -> None:
    runner = Runner("http://127.0.0.1:1", "good", secret_store=FileSecretStore(tmp_path))
    for index in range(MAX_JOB_DECLARATIONS):
        runner.register(f"key-{index}", handler_ok, job=JobDeclaration(f"job-{index}", "0 * * * * *"))
    with pytest.raises(ValueError, match="at most 128"):
        runner.register("one-too-many", handler_ok, job=JobDeclaration("one-too-many", "0 * * * * *"))
    # A handler without a declaration is still accepted.
    runner.register("plain", handler_ok)


def test_the_readme_declaration_example_announces_its_job(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, caplog: pytest.LogCaptureFixture
) -> None:
    readme = (Path(__file__).resolve().parents[1] / "README.md").read_text()
    match = re.search(r"<!-- declaration-example:start -->\n```python\n(.*?)```\n<!-- declaration-example:end -->", readme, re.DOTALL)
    assert match is not None, "README.md has no declaration example block"

    async def scenario() -> None:
        async with FakeTron() as tron:
            tron.answer_announcement = lambda _: announced([result("nightly-report", protocol.Status.APPLIED)])
            monkeypatch.setenv("TRON_URL", tron.url)
            monkeypatch.setenv("TRON_WORKER_KEY", "good")
            monkeypatch.setenv("TRON_SECRET_DIR", str(tmp_path / "secrets"))
            namespace: dict[str, Any] = {}
            exec(compile(match.group(1), "README.md", "exec"), namespace)
            runner: Runner = namespace["runner"]
            async with runner:
                pass
            [job] = tron.raw_announcements[0]["jobs"]
            assert job["name"] == "nightly-report"
            assert job["handler_key"] == "send-report"
            assert tron.raw_announcements[0]["handler_keys"] == ["send-report", "ad-hoc"]

    run(scenario)
