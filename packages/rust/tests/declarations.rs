//! Jobs declared beside their handlers, against a scripted Tron on a local socket, using only the generated frame types.
mod support;
use cruma_tron_runner::{
    protocol::{
        AcceptFrame, AcceptedFrame, AcceptedFrameType, AnnounceFrame, AnnouncedFrame, AnnouncedFrameType, AuthenticateFrame,
        AuthenticatedFrame, AuthenticatedFrameType, DeclaredVersion, JobDeclarationConflict, JobDeclarationOutcome, JobDeclarationRefusal,
        JobDeclarationResult, NotificationEvent, OverlapPolicy, ProtocolErrorFrame, ProtocolErrorFrameType, ProtocolViolation, ReportFrame,
        ReportRecordedEventType, ReportRecordedFrame, RetryBackoff, RunnerFrameKind, RunnerFrameTag, Status, WorkFrame, WorkFrameType,
    },
    Backoff, DeliveryMode, Endpoint, Error, Event, FileSecretStore, JobDeclaration, MissedRun, Retries, Runner, RunnerBuilder,
    MAX_JOB_DECLARATIONS,
};
use futures_util::{SinkExt, StreamExt};
use serde::{de::DeserializeOwned, Serialize};
use std::{
    sync::{Mutex, OnceLock},
    thread::ThreadId,
    time::Duration,
};
use tokio::{net::TcpListener, sync::mpsc};
use tokio_tungstenite::{accept_async, tungstenite::Message, WebSocketStream};

type Server = WebSocketStream<tokio::net::TcpStream>;

const DELIVERY: &str = "5b6c1c0e-2f0a-4c8e-9d54-0a7a1d6a2b01";
const JOB_ID: &str = "7d1f3c55-0c39-4a4e-8f35-57a6b1d2c901";
const NOT_SUPPORTED_LINE: &str = "declarations not supported by this server";

/// Every log record, with the thread that wrote it. Each `#[tokio::test]` runs on its own current-thread runtime, so a
/// test reads only its own runner's lines.
struct CapturedLog(Mutex<Vec<(ThreadId, log::Level, String)>>);

impl log::Log for CapturedLog {
    fn enabled(&self, _: &log::Metadata<'_>) -> bool {
        true
    }

    fn log(&self, record: &log::Record<'_>) {
        self.0
            .lock()
            .unwrap()
            .push((std::thread::current().id(), record.level(), record.args().to_string()));
    }

    fn flush(&self) {}
}

fn captured() -> &'static CapturedLog {
    static LOG: OnceLock<&'static CapturedLog> = OnceLock::new();
    LOG.get_or_init(|| {
        let log: &'static CapturedLog = Box::leak(Box::new(CapturedLog(Mutex::new(Vec::new()))));
        log::set_logger(log).unwrap();
        log::set_max_level(log::LevelFilter::Trace);
        log
    })
}

/// This test's log lines at `level` that contain `needle`.
fn lines(level: log::Level, needle: &str) -> Vec<String> {
    let me = std::thread::current().id();
    captured()
        .0
        .lock()
        .unwrap()
        .iter()
        .filter(|(thread, at, line)| *thread == me && *at == level && line.contains(needle))
        .map(|(_, _, line)| line.clone())
        .collect()
}

async fn listen() -> (TcpListener, Endpoint) {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let endpoint = Endpoint::from_websocket_url(&format!("ws://{}/", listener.local_addr().unwrap())).unwrap();
    (listener, endpoint)
}

async fn send<T: Serialize>(server: &mut Server, frame: &T) {
    server.send(Message::text(serde_json::to_string(frame).unwrap())).await.unwrap();
}

async fn receive_as<T: DeserializeOwned>(server: &mut Server, kind: RunnerFrameKind) -> T {
    let text = loop {
        match server.next().await.expect("the runner closed the connection").unwrap() {
            Message::Text(text) => break text.as_str().to_owned(),
            Message::Close(_) => panic!("the runner closed the connection"),
            _ => {}
        }
    };
    let tag: RunnerFrameTag = serde_json::from_str(&text).unwrap();
    assert_eq!(tag.runner_frame_tag_type, kind, "{text}");
    serde_json::from_str(&text).unwrap()
}

/// Accepts a connection, authenticates it and returns the runner's announcement, unanswered.
async fn authenticate(listener: &TcpListener) -> (Server, AnnounceFrame) {
    let (stream, _) = listener.accept().await.unwrap();
    let mut server = accept_async(stream).await.unwrap();
    receive_as::<AuthenticateFrame>(&mut server, RunnerFrameKind::Authenticate).await;
    send(
        &mut server,
        &AuthenticatedFrame {
            session_id: "session".into(),
            authenticated_frame_type: AuthenticatedFrameType::Authenticated,
            worker_api_key_id: "key".into(),
        },
    )
    .await;
    let announce = receive_as(&mut server, RunnerFrameKind::Announce).await;
    (server, announce)
}

async fn announced(server: &mut Server, jobs: Option<Vec<JobDeclarationResult>>) {
    send(
        server,
        &AnnouncedFrame {
            jobs,
            announced_frame_type: AnnouncedFrameType::Announced,
        },
    )
    .await;
}

/// What a Tron without declaration support answers an announcement carrying `jobs`.
async fn malformed(server: &mut Server) {
    send(
        server,
        &ProtocolErrorFrame {
            reason: ProtocolViolation::MalformedMessage,
            protocol_error_frame_type: ProtocolErrorFrameType::ProtocolError,
        },
    )
    .await;
}

fn result(
    name: &str,
    status: Status,
    reason: Option<JobDeclarationRefusal>,
    conflict: Option<JobDeclarationConflict>,
) -> JobDeclarationResult {
    JobDeclarationResult {
        name: name.into(),
        outcome: JobDeclarationOutcome {
            job_id: (status != Status::Refused).then(|| JOB_ID.into()),
            status,
            reason,
            conflict,
        },
    }
}

/// Sends `work` for `handler_key`, answers the accept, records the runner's report and returns it.
async fn deliver(server: &mut Server, handler_key: &str) -> ReportFrame {
    send(
        server,
        &WorkFrame {
            accept_deadline: "2026-01-02T03:04:35Z".into(),
            attempt: Some(1),
            delivery_id: DELIVERY.into(),
            handler_key: handler_key.into(),
            job_id: JOB_ID.into(),
            job_name: "job".into(),
            run_id: "run".into(),
            scheduled_for: "2026-01-02T03:04:05Z".into(),
            state: None,
            work_frame_type: WorkFrameType::Work,
        },
    )
    .await;
    receive_as::<AcceptFrame>(server, RunnerFrameKind::Accept).await;
    send(
        server,
        &AcceptedFrame {
            delivery_id: DELIVERY.into(),
            secret: "the-secret".into(),
            accepted_frame_type: AcceptedFrameType::Accepted,
        },
    )
    .await;
    let report: ReportFrame = receive_as(server, RunnerFrameKind::Report).await;
    send(
        server,
        &ReportRecordedFrame {
            delivery_id: DELIVERY.into(),
            late: false,
            state_refused: None,
            report_recorded_frame_type: ReportRecordedEventType::ReportRecorded,
        },
    )
    .await;
    report
}

fn events() -> (impl Fn(Event) + Send + Sync + 'static, mpsc::UnboundedReceiver<Event>) {
    let (sender, receiver) = mpsc::unbounded_channel();
    (move |event| drop(sender.send(event)), receiver)
}

async fn next_event(receiver: &mut mpsc::UnboundedReceiver<Event>) -> Event {
    tokio::time::timeout(Duration::from_secs(10), receiver.recv())
        .await
        .expect("no event in time")
        .expect("event channel closed")
}

fn builder(endpoint: Endpoint) -> RunnerBuilder {
    captured();
    Runner::builder(endpoint, "token")
        .secret_store(FileSecretStore::new(tempfile::tempdir().unwrap().keep()).unwrap())
        .backoff(Backoff {
            initial: Duration::from_millis(10),
            max: Duration::from_millis(50),
        })
}

#[tokio::test]
async fn declarations_are_announced_with_their_handler_and_each_answer_is_an_event_and_a_log_line() {
    support::within(async move {
        let (listener, endpoint) = listen().await;
        let (callback, mut events) = events();
        let runner = tokio::spawn(
            builder(endpoint)
                .on_event(callback)
                .on("plain", |_| async { Ok("plain ran".to_owned()) })
                .on_job(
                    "report",
                    JobDeclaration::new("nightly-report", "0 30 5 * * *")
                        .time_zone("Europe/Stockholm")
                        .overlap_policy(OverlapPolicy::Skip)
                        .retry_policy(Retries::new(3, RetryBackoff::Exponential, 5, 60).on_err())
                        .notifications([NotificationEvent::Failed], None),
                    |_| async { Ok("report ran".to_owned()) },
                )
                .on_job(
                    "cleanup",
                    JobDeclaration::new("hourly-cleanup", "not a cron")
                        .missed_run(MissedRun::DeferredUntilRunner { limit: 1 })
                        .delivery_mode(DeliveryMode::OneRunner),
                    |_| async { Ok("cleanup ran".to_owned()) },
                )
                .on_job("sync", JobDeclaration::new("sync", "0 0 * * * *"), |_| async {
                    Ok("sync ran".to_owned())
                })
                .connect(),
        );
        let (mut server, announce) = authenticate(&listener).await;
        let jobs = announce.announcement.jobs.expect("the announcement carries the declarations");
        let declared: Vec<(&str, &str)> = jobs.iter().map(|job| (job.name.as_str(), job.handler_key.as_str())).collect();
        assert_eq!(
            declared,
            [("nightly-report", "report"), ("hourly-cleanup", "cleanup"), ("sync", "sync")]
        );
        assert_eq!(jobs[0].time_zone.as_deref(), Some("Europe/Stockholm"));
        assert_eq!(jobs[0].overlap_policy, Some(OverlapPolicy::Skip));
        assert_eq!(
            jobs[0].retry_policy.as_ref().map(|retries| (retries.max_attempts, retries.on_err)),
            Some((3, true))
        );
        assert_eq!(announce.announcement.handler_keys, ["cleanup", "plain", "report", "sync"]);

        let conflict = JobDeclarationConflict {
            pinned: DeclaredVersion {
                declaration_hash: "pinned-hash".into(),
                runner_version: None,
                sdk_version: Some("0.2.0".into()),
            },
            others: Vec::new(),
        };
        let answers = vec![
            result("nightly-report", Status::Applied, None, None),
            result("hourly-cleanup", Status::Refused, Some(JobDeclarationRefusal::InvalidCron), None),
            result("sync", Status::Conflict, None, Some(conflict)),
        ];
        announced(&mut server, Some(answers.clone())).await;
        let runner = runner.await.unwrap().expect("a refused declaration does not fail the connect");
        assert!(matches!(next_event(&mut events).await, Event::Connected { .. }));
        for expected in &answers {
            match next_event(&mut events).await {
                Event::JobDeclared(answer) => assert_eq!(&answer, expected),
                other => panic!("expected the answer for {}, got {other:?}", expected.name),
            }
        }
        assert_eq!(lines(log::Level::Warn, "\"hourly-cleanup\" refused: InvalidCron").len(), 1);
        assert_eq!(lines(log::Level::Warn, "\"sync\" conflicts").len(), 1);
        assert_eq!(lines(log::Level::Info, "\"nightly-report\" applied").len(), 1);

        // The refused job's handler is still served.
        let report = deliver(&mut server, "cleanup").await;
        assert_eq!(report.outcome.ok.as_deref(), Some("cleanup ran"));
        runner.stop().await;
    })
    .await
}

#[tokio::test]
async fn a_runner_without_declarations_announces_no_jobs_field() {
    support::within(async move {
        let (listener, endpoint) = listen().await;
        let (callback, mut events) = events();
        let runner = tokio::spawn(
            builder(endpoint)
                .on_event(callback)
                .on("plain", |_| async { Ok(String::new()) })
                .connect(),
        );
        let (stream, _) = listener.accept().await.unwrap();
        let mut server = accept_async(stream).await.unwrap();
        receive_as::<AuthenticateFrame>(&mut server, RunnerFrameKind::Authenticate).await;
        send(
            &mut server,
            &AuthenticatedFrame {
                session_id: "session".into(),
                authenticated_frame_type: AuthenticatedFrameType::Authenticated,
                worker_api_key_id: "key".into(),
            },
        )
        .await;
        let text = match server.next().await.unwrap().unwrap() {
            Message::Text(text) => text.as_str().to_owned(),
            other => panic!("expected the announcement, got {other:?}"),
        };
        assert!(!text.contains("\"jobs\""), "the announcement must omit the jobs field: {text}");
        announced(&mut server, None).await;
        let runner = runner.await.unwrap().unwrap();
        assert!(matches!(next_event(&mut events).await, Event::Connected { .. }));
        let report = deliver(&mut server, "plain").await;
        assert_eq!(report.outcome.ok.as_deref(), Some(""));
        assert!(lines(log::Level::Warn, NOT_SUPPORTED_LINE).is_empty());
        runner.stop().await;
        while let Ok(event) = events.try_recv() {
            assert!(
                !matches!(event, Event::JobDeclared(_) | Event::DeclarationsUnsupported),
                "a runner without declarations reports nothing about them: {event:?}"
            );
        }
    })
    .await
}

#[tokio::test]
async fn a_tron_that_cannot_read_declarations_is_reported_once_and_every_handler_is_still_served() {
    support::within(async move {
        let (listener, endpoint) = listen().await;
        let (callback, mut events) = events();
        let runner = tokio::spawn(
            builder(endpoint)
                .on_event(callback)
                .on_job("report", JobDeclaration::new("nightly-report", "0 30 5 * * *"), |_| async {
                    Ok("report ran".to_owned())
                })
                .connect(),
        );
        // An older Tron cannot decode `jobs`: it answers `malformed_message` and leaves the connection unannounced.
        let (mut first, announce) = authenticate(&listener).await;
        assert!(announce.announcement.jobs.is_some());
        malformed(&mut first).await;
        let again: AnnounceFrame = receive_as(&mut first, RunnerFrameKind::Announce).await;
        assert_eq!(
            again.announcement.jobs, None,
            "the second announcement on the connection carries no jobs"
        );
        assert_eq!(again.announcement.handler_keys, ["report"]);
        announced(&mut first, None).await;
        let runner = runner.await.unwrap().expect("a Tron without declaration support still connects");
        assert!(matches!(next_event(&mut events).await, Event::Connected { .. }));
        assert!(matches!(next_event(&mut events).await, Event::DeclarationsUnsupported));
        let report = deliver(&mut first, "report").await;
        assert_eq!(report.outcome.ok.as_deref(), Some("report ran"));

        // After a reconnect the runner offers its declarations again, and falls back again without a second report.
        first.close(None).await.unwrap();
        drop(first);
        let (mut second, announce) = authenticate(&listener).await;
        assert!(announce.announcement.jobs.is_some(), "a reconnect offers the declarations again");
        malformed(&mut second).await;
        receive_as::<AnnounceFrame>(&mut second, RunnerFrameKind::Announce).await;
        announced(&mut second, None).await;
        // The first connection's delivery events are still queued; skip to the reconnect.
        loop {
            if let Event::Connected { .. } = next_event(&mut events).await {
                break;
            }
        }
        // Another round trip, so a second `DeclarationsUnsupported` would already be queued behind `Connected`.
        let report = deliver(&mut second, "report").await;
        assert_eq!(report.outcome.ok.as_deref(), Some("report ran"));
        let after_reconnect = next_event(&mut events).await;
        assert!(matches!(after_reconnect, Event::DeliveryAccepted { .. }), "got {after_reconnect:?}");
        assert_eq!(lines(log::Level::Warn, NOT_SUPPORTED_LINE).len(), 1, "one log line per runner");
        runner.stop().await;
    })
    .await
}

#[tokio::test]
async fn a_tron_that_announces_without_answering_the_jobs_is_reported_as_not_supporting_them() {
    support::within(async move {
        let (listener, endpoint) = listen().await;
        let (callback, mut events) = events();
        let runner = tokio::spawn(
            builder(endpoint)
                .on_event(callback)
                .on_job("report", JobDeclaration::new("nightly-report", "0 30 5 * * *"), |_| async {
                    Ok(String::new())
                })
                .connect(),
        );
        let (mut server, _) = authenticate(&listener).await;
        announced(&mut server, None).await;
        let runner = runner.await.unwrap().unwrap();
        assert!(matches!(next_event(&mut events).await, Event::Connected { .. }));
        assert!(matches!(next_event(&mut events).await, Event::DeclarationsUnsupported));
        assert_eq!(lines(log::Level::Warn, NOT_SUPPORTED_LINE).len(), 1);
        runner.stop().await;
    })
    .await
}

#[tokio::test]
async fn a_malformed_message_answer_without_declarations_is_still_an_announcement_rejection() {
    support::within(async move {
        let (listener, endpoint) = listen().await;
        tokio::spawn(async move {
            let (mut server, _) = authenticate(&listener).await;
            malformed(&mut server).await;
            // Hold the connection open: the runner must give up on its own.
            tokio::time::sleep(Duration::from_secs(5)).await;
        });
        let result = builder(endpoint).on("plain", |_| async { Ok(String::new()) }).connect().await;
        assert!(
            matches!(result, Err(Error::AnnouncementRejected(ProtocolViolation::MalformedMessage))),
            "got {:?}",
            result.err()
        );
    })
    .await
}

#[tokio::test]
async fn more_declarations_than_tron_takes_is_a_configuration_error() {
    support::within(async move {
        let (_listener, endpoint) = listen().await;
        let mut builder = builder(endpoint);
        for index in 0..=MAX_JOB_DECLARATIONS {
            builder = builder.on_job(
                format!("h{index}"),
                JobDeclaration::new(format!("j{index}"), "0 0 * * * *"),
                |_| async { Ok(String::new()) },
            );
        }
        assert!(matches!(builder.connect().await, Err(Error::Configuration(_))));
    })
    .await
}

/// The declaration example in README.md, run as written: the lines between the `declaration-example` markers are the
/// README's block, and `the_readme_shows_the_declaration_example_exactly_as_tested` keeps the two equal.
#[tokio::test]
async fn the_readme_declaration_example_announces_its_job_and_serves_it() -> Result<(), Box<dyn std::error::Error>> {
    support::within(readme_declaration_example()).await
}

/// The body of `the_readme_declaration_example_announces_its_job_and_serves_it`, kept at the README's indentation.
async fn readme_declaration_example() -> Result<(), Box<dyn std::error::Error>> {
    captured();
    let (listener, endpoint) = listen().await;
    let directory = tempfile::tempdir()?;
    std::env::set_var("TRON_URL", endpoint.websocket_url().replacen("ws://", "http://", 1));
    std::env::set_var("TRON_WORKER_KEY", "documented-key");
    std::env::set_var("TRON_SECRET_DIR", directory.path());

    let tron = tokio::spawn(async move {
        let (mut server, announce) = authenticate(&listener).await;
        announced(&mut server, Some(vec![result("nightly-report", Status::Applied, None, None)])).await;
        let report = deliver(&mut server, "send-report").await;
        (announce, report)
    });

    // declaration-example:start
    use cruma_tron_runner::{
        protocol::{NotificationEvent, OverlapPolicy, RetryBackoff},
        DeliveryMode, Endpoint, FileSecretStore, JobDeclaration, MissedRun, Retries, Runner,
    };

    let endpoint = Endpoint::from_base_url(&std::env::var("TRON_URL")?)?;
    let nightly = JobDeclaration::new("nightly-report", "0 30 5 * * *") // cron with a seconds field
        .time_zone("Europe/Stockholm")
        .overlap_policy(OverlapPolicy::Skip)
        .retry_policy(Retries::new(3, RetryBackoff::Exponential, 30, 600).on_err())
        .missed_run(MissedRun::DeferredUntilRunner { limit: 1 })
        .delivery_mode(DeliveryMode::OneRunner)
        .delivery_timeout_seconds(30)
        .lateness_threshold_seconds(600)
        .notifications([NotificationEvent::Failed, NotificationEvent::Missed], None);
    let runner = Runner::builder(endpoint, std::env::var("TRON_WORKER_KEY")?)
        .secret_store(FileSecretStore::new(std::env::var("TRON_SECRET_DIR")?)?)
        .on_job("send-report", nightly, |job| async move {
            Ok(format!("sent the report for {}", job.job_name))
        })
        .on("ad-hoc", |_| async { Ok("ran".to_owned()) }) // a handler without a declaration, exactly as before
        .connect()
        .await?;
    // declaration-example:end

    let (announce, report) = tron.await?;
    let jobs = announce.announcement.jobs.expect("the announcement carries the declaration");
    let declared: Vec<(&str, &str, Option<&str>)> = jobs
        .iter()
        .map(|job| (job.name.as_str(), job.handler_key.as_str(), job.time_zone.as_deref()))
        .collect();
    assert_eq!(declared, [("nightly-report", "send-report", Some("Europe/Stockholm"))]);
    assert_eq!(announce.announcement.handler_keys, ["ad-hoc", "send-report"]);
    assert_eq!(report.outcome.ok.as_deref(), Some("sent the report for job"));
    runner.stop().await;
    Ok(())
}

#[test]
fn the_readme_shows_the_declaration_example_exactly_as_tested() {
    const START: &str = "<!-- declaration-example:start -->\n```rust\n";
    const END: &str = "```\n<!-- declaration-example:end -->";
    let package = std::path::Path::new(env!("CARGO_MANIFEST_DIR"));
    let readme = std::fs::read_to_string(package.join("README.md")).unwrap();
    let start = readme.find(START).expect("README.md has no declaration example block") + START.len();
    let end = start
        + readme[start..]
            .find(END)
            .expect("README.md's declaration example block is not closed");

    let source = std::fs::read_to_string(package.join("tests/declarations.rs")).unwrap();
    let lines: Vec<&str> = source.lines().collect();
    let from = lines.iter().position(|line| line.trim() == "// declaration-example:start").unwrap() + 1;
    let to = lines.iter().position(|line| line.trim() == "// declaration-example:end").unwrap();
    let region = &lines[from..to];
    let indent = region
        .iter()
        .filter(|line| !line.trim().is_empty())
        .map(|line| line.len() - line.trim_start().len())
        .min()
        .unwrap();
    let tested: String = region
        .iter()
        .map(|line| format!("{}\n", line.get(indent..).unwrap_or("")))
        .collect();
    assert_eq!(&readme[start..end], tested);
}
