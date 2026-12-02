"""Python SDK for running Tron jobs on your own machines.

    runner = Runner("https://tron.example.com", token, secret_store=FileSecretStore("secrets"))

    @runner.handler("send-report")
    async def send_report(delivery: Delivery) -> Outcome:
        return Ok("sent")

    await runner.run()

Protocol messages are generated from Tron's published AsyncAPI document (`tron_runner.generated`);
`PROTOCOL_VERSION` is the runner protocol version this package speaks.
"""

from ._version import __version__
from .declaration import (
    MAX_JOB_DECLARATIONS,
    AtLeast,
    AtMost,
    DeferMissedUntilRunner,
    DeliveryMode,
    EveryConnected,
    JobDeclaration,
    MissedRun,
    Notifications,
    OneRunner,
    Retries,
    SkipMissed,
)
from .errors import (
    AcceptRefusedError,
    AnnouncementRejectedError,
    AuthenticationFailedError,
    ConnectError,
    DeliveryLostError,
    MalformedFrameError,
    MissingSecretError,
    ProtocolViolationError,
    ReportRejectedError,
    RunnerCrashedError,
    SecretStoreError,
    TronRunnerError,
    UnreachableError,
    UnknownHandlerError,
)
from .generated.protocol import JobDeclarationRefusal, JobDeclarationResult, NotificationEvent, OverlapPolicy, RetryBackoff
from .generated.protocol_version import PROTOCOL_DOCUMENT_VERSION, PROTOCOL_VERSION, RUNNER_CHANNEL_ADDRESS
from .outcomes import Delivery, Err, Handler, Ok, Outcome, RecordedReport
from .runner import Runner, runner_url
from .secret_store import FileSecretStore, SecretStore

__all__ = [
    "MAX_JOB_DECLARATIONS",
    "PROTOCOL_DOCUMENT_VERSION",
    "PROTOCOL_VERSION",
    "RUNNER_CHANNEL_ADDRESS",
    "AcceptRefusedError",
    "AnnouncementRejectedError",
    "AtLeast",
    "AtMost",
    "AuthenticationFailedError",
    "ConnectError",
    "DeferMissedUntilRunner",
    "Delivery",
    "DeliveryLostError",
    "DeliveryMode",
    "Err",
    "EveryConnected",
    "FileSecretStore",
    "Handler",
    "JobDeclaration",
    "JobDeclarationRefusal",
    "JobDeclarationResult",
    "MalformedFrameError",
    "MissedRun",
    "MissingSecretError",
    "NotificationEvent",
    "Notifications",
    "Ok",
    "OneRunner",
    "Outcome",
    "OverlapPolicy",
    "ProtocolViolationError",
    "RecordedReport",
    "ReportRejectedError",
    "Retries",
    "RetryBackoff",
    "Runner",
    "RunnerCrashedError",
    "SecretStore",
    "SecretStoreError",
    "SkipMissed",
    "TronRunnerError",
    "UnknownHandlerError",
    "UnreachableError",
    "__version__",
    "runner_url",
]
