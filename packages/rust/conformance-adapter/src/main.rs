//! The smallest program that exposes `cruma-tron-runner` to the conformance suite: JSON commands on
//! stdin, JSON events on stdout (conformance/README.md). Every message is a generated type; the SDK
//! is driven only through its public API.
use async_trait::async_trait;
use cruma_tron_runner::{
    protocol::{
        self, AcceptRefusedEvent, AcceptRefusedEventType, AdapterCommandKind, AdapterCommandTag, AdapterErrorEvent, AdapterErrorEventType,
        ConnectFailedEvent, ConnectFailedEventType, ConnectFailure, ConnectedEvent, ConnectedEventType, DeliveryAcceptedEvent,
        DeliveryAcceptedEventType, HandlerInvokedEvent, HandlerInvokedEventType, HandlerOutcomeKind, ListPendingCommand, Mode,
        PendingEvent, PendingEventType, Policy, ReadyEvent, ReadyEventType, ReportPendingCommand, ReportRecordedEvent,
        ReportRecordedEventType, ReportRejectedEvent, ReportRejectedEventType, SecretStoreKind, StartCommand, StoppedEvent,
        StoppedEventType, UnknownHandlerEvent, UnknownHandlerEventType,
    },
    DeliveryMode, Endpoint, Error, Event, FileSecretStore, JobDeclaration, MissedRun, Retries, Runner, SecretStore, SecretStoreError,
    SDK_VERSION, SUPPORTED_PROTOCOL,
};
use rustls_pki_types::{pem::PemObject, CertificateDer};
use serde::Serialize;
use std::{io::Write, process::ExitCode, sync::Arc, time::Duration};
use tokio::io::{AsyncBufReadExt, BufReader};

fn emit<T: Serialize>(event: &T) {
    let mut line = serde_json::to_string(event).expect("generated events always serialize");
    line.push('\n');
    let mut stdout = std::io::stdout().lock();
    let _ = stdout.write_all(line.as_bytes()).and_then(|()| stdout.flush());
}

fn fail(message: impl ToString) {
    emit(&AdapterErrorEvent {
        message: message.to_string(),
        adapter_error_event_type: AdapterErrorEventType::Error,
    });
}

const TAMPER_SUFFIX: &str = "-tampered";

/// Returns a wrong secret from `load`, so Tron rejects the report.
struct Tampered(FileSecretStore);

#[async_trait]
impl SecretStore for Tampered {
    async fn save(&self, delivery_id: &str, secret: &str) -> Result<(), SecretStoreError> {
        self.0.save(delivery_id, secret).await
    }
    async fn load(&self, delivery_id: &str) -> Result<Option<String>, SecretStoreError> {
        Ok(self.0.load(delivery_id).await?.map(|secret| secret + TAMPER_SUFFIX))
    }
    async fn remove(&self, delivery_id: &str) -> Result<(), SecretStoreError> {
        self.0.remove(delivery_id).await
    }
    async fn pending(&self) -> Result<Vec<String>, SecretStoreError> {
        self.0.pending().await
    }
}

/// Never forgets a secret, so a finished delivery can be reported a second time.
struct Retaining(FileSecretStore);

#[async_trait]
impl SecretStore for Retaining {
    async fn save(&self, delivery_id: &str, secret: &str) -> Result<(), SecretStoreError> {
        self.0.save(delivery_id, secret).await
    }
    async fn load(&self, delivery_id: &str) -> Result<Option<String>, SecretStoreError> {
        self.0.load(delivery_id).await
    }
    async fn remove(&self, _delivery_id: &str) -> Result<(), SecretStoreError> {
        Ok(())
    }
    async fn pending(&self) -> Result<Vec<String>, SecretStoreError> {
        self.0.pending().await
    }
}

fn on_event(event: Event) {
    match event {
        Event::Connected { session_id } => emit(&ConnectedEvent {
            session_id,
            connected_event_type: ConnectedEventType::Connected,
        }),
        Event::Disconnected => {}
        Event::DeliveryAccepted { delivery_id } => emit(&DeliveryAcceptedEvent {
            delivery_id,
            delivery_accepted_event_type: DeliveryAcceptedEventType::DeliveryAccepted,
        }),
        Event::ReportRecorded { delivery_id, late } => emit(&ReportRecordedEvent {
            delivery_id,
            late,
            report_recorded_event_type: ReportRecordedEventType::ReportRecorded,
        }),
        Event::Error(Error::AcceptRefused { delivery_id, reason }) => emit(&AcceptRefusedEvent {
            delivery_id,
            reason,
            accept_refused_event_type: AcceptRefusedEventType::AcceptRefused,
        }),
        Event::Error(Error::ReportRejected { delivery_id, reason }) => emit(&ReportRejectedEvent {
            delivery_id,
            reason,
            report_rejected_event_type: ReportRejectedEventType::ReportRejected,
        }),
        Event::Error(Error::UnknownHandler { delivery_id, handler_key }) => emit(&UnknownHandlerEvent {
            delivery_id,
            handler_key,
            unknown_handler_event_type: UnknownHandlerEventType::UnknownHandler,
        }),
        Event::Error(error) => fail(error),
        // Declaration results are the SDK's own log lines; the harness checks their effect on Tron's jobs.
        Event::JobDeclared(_) | Event::DeclarationsUnsupported => {}
        _ => {}
    }
}

/// The roots in the PEM file `SSL_CERT_FILE` names, so a release run can trust the throwaway CA its Tron is served under.
fn trusted_roots() -> Result<Vec<CertificateDer<'static>>, String> {
    let Some(file) = std::env::var_os("SSL_CERT_FILE") else {
        return Ok(Vec::new());
    };
    CertificateDer::pem_file_iter(&file)
        .map_err(|error| format!("cannot read SSL_CERT_FILE {file:?}: {error}"))?
        .collect::<Result<_, _>>()
        .map_err(|error| format!("cannot parse SSL_CERT_FILE {file:?}: {error}"))
}

/// A count or number of seconds from the harness, which the SDK's builder takes as `u32`.
fn whole(value: i64, what: &str) -> Result<u32, ()> {
    u32::try_from(value).map_err(|_| fail(format!("{what} {value} does not fit the SDK's u32")))
}

/// The harness's wire declaration, rebuilt through the SDK's public `JobDeclaration` builder.
fn declaration(wire: protocol::JobDeclaration) -> Result<JobDeclaration, ()> {
    let cron = wire
        .cron
        .ok_or_else(|| fail("this SDK adapter does not expose manual declarations"))?;
    let mut declaration = JobDeclaration::new(wire.name, cron);
    if let Some(time_zone) = wire.time_zone {
        declaration = declaration.time_zone(time_zone);
    }
    if let Some(policy) = wire.overlap_policy {
        declaration = declaration.overlap_policy(policy);
    }
    if let Some(policy) = wire.retry_policy {
        let mut retries = Retries::new(
            whole(policy.max_attempts, "max_attempts")?,
            policy.backoff,
            whole(policy.backoff_seconds, "backoff_seconds")?,
            whole(policy.max_backoff_seconds, "max_backoff_seconds")?,
        );
        if policy.on_err {
            retries = retries.on_err();
        }
        if policy.on_accept_timeout {
            retries = retries.on_accept_timeout();
        }
        if policy.on_disconnect {
            retries = retries.on_disconnect();
        }
        declaration = declaration.retry_policy(retries);
    }
    if let Some(missed) = wire.missed_run {
        declaration = declaration.missed_run(match missed.policy {
            Policy::Skip => MissedRun::Skip,
            Policy::DeferredUntilRunner => MissedRun::DeferredUntilRunner {
                limit: whole(missed.limit.unwrap_or(0), "missed_run.limit")?,
            },
        });
    }
    if let Some(delivery) = wire.delivery_mode {
        let count = || whole(delivery.count.unwrap_or(0), "delivery_mode.count");
        declaration = declaration.delivery_mode(match delivery.mode {
            Mode::OneRunner => DeliveryMode::OneRunner,
            Mode::EveryConnected => DeliveryMode::EveryConnected {
                minimum_success_count: delivery
                    .minimum_success_count
                    .map(|n| whole(n, "minimum_success_count"))
                    .transpose()?,
            },
            Mode::AdvancedAtMost => DeliveryMode::AdvancedAtMost { count: count()? },
            Mode::AdvancedAtLeast => DeliveryMode::AdvancedAtLeast { count: count()? },
        });
    }
    if let Some(seconds) = wire.delivery_timeout_seconds {
        declaration = declaration.delivery_timeout_seconds(whole(seconds, "delivery_timeout_seconds")?);
    }
    if let Some(seconds) = wire.lateness_threshold_seconds {
        declaration = declaration.lateness_threshold_seconds(whole(seconds, "lateness_threshold_seconds")?);
    }
    if let Some(seconds) = wire.miss_grace_seconds {
        declaration = declaration.miss_grace_seconds(whole(seconds, "miss_grace_seconds")?);
    }
    if let Some(notifications) = wire.notifications {
        let reminder = notifications
            .reminder_interval_seconds
            .map(|n| whole(n, "reminder_interval_seconds"))
            .transpose()?;
        declaration = declaration.notifications(notifications.events, reminder);
    }
    Ok(declaration)
}

async fn start(command: StartCommand) -> Result<Runner, ()> {
    let endpoint = Endpoint::from_websocket_url(&command.tron_url).map_err(fail)?;
    let files = FileSecretStore::new(&command.secret_store.directory).map_err(fail)?;
    let mut builder = Runner::builder(endpoint, command.token)
        .concurrency_capacity(command.concurrency_capacity.max(1) as u32)
        .on_event(on_event);
    for root in trusted_roots().map_err(fail)? {
        builder = builder.trust_root(root);
    }
    if let Some(name) = command.display_name {
        builder = builder.display_name(name);
    }
    if let Some(version) = command.runner_version {
        builder = builder.runner_version(version);
    }
    if let Some(labels) = command.labels {
        builder = builder.labels(labels);
    }
    builder = match command.secret_store.kind {
        SecretStoreKind::File => builder.secret_store(files),
        SecretStoreKind::Tampered => builder.secret_store(Tampered(files)),
        SecretStoreKind::Retaining => builder.secret_store(Retaining(files)),
    };
    for script in command.handlers {
        let declaration = script.declaration.clone().map(declaration).transpose()?;
        let script = Arc::new(script);
        let handler = {
            let script = Arc::clone(&script);
            move |job: cruma_tron_runner::Job| {
                let script = Arc::clone(&script);
                async move {
                    emit(&HandlerInvokedEvent {
                        handler_key: job.handler_key,
                        delivery_id: job.delivery_id,
                        run_id: job.run_id,
                        job_id: job.job_id,
                        job_name: job.job_name,
                        attempt: None,
                        state: None,
                        handler_invoked_event_type: HandlerInvokedEventType::HandlerInvoked,
                    });
                    tokio::time::sleep(Duration::from_millis(script.delay_ms.max(0) as u64)).await;
                    match script.outcome {
                        HandlerOutcomeKind::ReplyOk => Ok(script.message.clone()),
                        HandlerOutcomeKind::ReplyErr => Err(script.message.clone()),
                    }
                }
            }
        };
        builder = match declaration {
            Some(declaration) => builder.on_job(script.handler_key.clone(), declaration, handler),
            None => builder.on(script.handler_key.clone(), handler),
        };
    }
    match builder.connect().await {
        Ok(runner) => Ok(runner),
        Err(error) => {
            let reason = match error {
                Error::Unreachable(_) => ConnectFailure::Unreachable,
                Error::AuthenticationFailed => ConnectFailure::AuthenticationFailed,
                Error::AnnouncementRejected(_) => ConnectFailure::AnnouncementRejected,
                other => {
                    fail(other);
                    return Err(());
                }
            };
            emit(&ConnectFailedEvent {
                reason,
                connect_failed_event_type: ConnectFailedEventType::ConnectFailed,
            });
            Err(())
        }
    }
}

fn require(runner: &Option<Runner>) -> Result<&Runner, ()> {
    runner.as_ref().ok_or_else(|| fail("no start command was received"))
}

fn parse<T: serde::de::DeserializeOwned>(line: &str) -> Result<T, ()> {
    serde_json::from_str(line).map_err(fail)
}

#[tokio::main]
async fn main() -> ExitCode {
    emit(&ReadyEvent {
        protocol_version: SUPPORTED_PROTOCOL,
        sdk_version: SDK_VERSION.to_owned(),
        ready_event_type: ReadyEventType::Ready,
    });
    let mut runner: Option<Runner> = None;
    let mut lines = BufReader::new(tokio::io::stdin()).lines();
    while let Ok(Some(line)) = lines.next_line().await {
        let Ok(tag) = parse::<AdapterCommandTag>(&line) else { continue };
        match tag.adapter_command_tag_type {
            AdapterCommandKind::Start => {
                if let Ok(command) = parse::<StartCommand>(&line) {
                    // A failed start has already been reported as `connect_failed` or `error`.
                    runner = start(command).await.ok();
                }
            }
            AdapterCommandKind::ReportPending => {
                let (Ok(command), Ok(runner)) = (parse::<ReportPendingCommand>(&line), require(&runner)) else {
                    continue;
                };
                let result = match (command.outcome.ok, command.outcome.err) {
                    (Some(message), None) => Ok(message),
                    (None, Some(message)) => Err(message),
                    _ => {
                        fail("an outcome is exactly one of ok and err");
                        continue;
                    }
                };
                if let Err(error) = runner.report(&command.delivery_id, result).await {
                    fail(error);
                }
            }
            AdapterCommandKind::Checkpoint => fail("this SDK adapter does not expose run state"),
            AdapterCommandKind::ListPending => {
                let (Ok(_), Ok(runner)) = (parse::<ListPendingCommand>(&line), require(&runner)) else {
                    continue;
                };
                match runner.pending_deliveries().await {
                    Ok(delivery_ids) => emit(&PendingEvent {
                        delivery_ids,
                        pending_event_type: PendingEventType::Pending,
                    }),
                    Err(error) => fail(error),
                }
            }
            AdapterCommandKind::Stop => {
                if let Some(runner) = runner.take() {
                    runner.stop().await;
                }
                emit(&StoppedEvent {
                    stopped_event_type: StoppedEventType::Stopped,
                });
                return ExitCode::SUCCESS;
            }
        }
    }
    ExitCode::SUCCESS
}
