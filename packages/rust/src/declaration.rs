//! Jobs declared in code, beside the handler that runs them.

use crate::protocol::{
    self, DeliveryModeClass, JobDeclarationNotifications, JobDeclarationOutcome, JobDeclarationResult, MissedRunClass, Mode,
    NotificationEvent, OverlapPolicy, Policy, RetryBackoff, Status,
};

/// The most job declarations one announcement may carry. Tron rejects a larger announcement as a whole.
pub const MAX_JOB_DECLARATIONS: usize = 128;

/// The response-excerpt limit sent with every declared retry policy. Response excerpts are a webhook-job setting that
/// runner jobs never use; Tron still validates the value, so the SDK sends Tron's own default.
const UNUSED_RESPONSE_EXCERPT_MAX_BYTES: i64 = 512;

/// A scheduled job declared beside its handler with [`RunnerBuilder::on_job`](crate::RunnerBuilder::on_job). Tron creates
/// the job on the runner's announcement, keeps it matching the declaration, and marks it as managed by code.
///
/// Every setting left out takes Tron's default for a declared job: UTC, overlapping runs allowed, no retries, one runner per
/// run, a missed run skipped, and the notification settings the job already has.
///
/// ```
/// use cruma_tron_runner::{protocol::{NotificationEvent, OverlapPolicy, RetryBackoff}, JobDeclaration, Retries};
///
/// let nightly = JobDeclaration::new("nightly-report", "0 30 5 * * *")
///     .time_zone("Europe/Stockholm")
///     .overlap_policy(OverlapPolicy::Skip)
///     .retry_policy(Retries::new(3, RetryBackoff::Exponential, 30, 600).on_err())
///     .notifications([NotificationEvent::Failed, NotificationEvent::Missed], None);
/// ```
#[derive(Debug, Clone, PartialEq)]
pub struct JobDeclaration {
    name: String,
    cron: String,
    time_zone: Option<String>,
    overlap_policy: Option<OverlapPolicy>,
    retry_policy: Option<Retries>,
    missed_run: Option<MissedRun>,
    delivery_mode: Option<DeliveryMode>,
    delivery_timeout_seconds: Option<u32>,
    lateness_threshold_seconds: Option<u32>,
    miss_grace_seconds: Option<u32>,
    notifications: Option<JobDeclarationNotifications>,
}

impl JobDeclaration {
    /// A job called `name` (unique among this runner's declarations) scheduled by `cron`, a cron expression with a seconds
    /// field such as `0 30 5 * * *`.
    pub fn new(name: impl Into<String>, cron: impl Into<String>) -> Self {
        Self {
            name: name.into(),
            cron: cron.into(),
            time_zone: None,
            overlap_policy: None,
            retry_policy: None,
            missed_run: None,
            delivery_mode: None,
            delivery_timeout_seconds: None,
            lateness_threshold_seconds: None,
            miss_grace_seconds: None,
            notifications: None,
        }
    }

    /// The job's name.
    pub fn name(&self) -> &str {
        &self.name
    }

    /// The IANA time-zone name the cron expression is read in, such as `Europe/Stockholm` (default UTC).
    pub fn time_zone(mut self, time_zone: impl Into<String>) -> Self {
        self.time_zone = Some(time_zone.into());
        self
    }

    /// What to do when an occurrence is due while an earlier run is still active.
    pub fn overlap_policy(mut self, policy: OverlapPolicy) -> Self {
        self.overlap_policy = Some(policy);
        self
    }

    /// Attempts, backoff and which failures are retried (default: no retries).
    pub fn retry_policy(mut self, retries: Retries) -> Self {
        self.retry_policy = Some(retries);
        self
    }

    /// What to do when no runner is available at a scheduled time (default: skip the occurrence).
    pub fn missed_run(mut self, missed_run: MissedRun) -> Self {
        self.missed_run = Some(missed_run);
        self
    }

    /// How many connected runners each run goes to (default: one).
    pub fn delivery_mode(mut self, mode: DeliveryMode) -> Self {
        self.delivery_mode = Some(mode);
        self
    }

    /// Seconds a runner has to accept a delivery (Tron's default 30).
    pub fn delivery_timeout_seconds(mut self, seconds: u32) -> Self {
        self.delivery_timeout_seconds = Some(seconds);
        self
    }

    /// Seconds after the scheduled time a result counts as late (Tron's default 60).
    pub fn lateness_threshold_seconds(mut self, seconds: u32) -> Self {
        self.lateness_threshold_seconds = Some(seconds);
        self
    }

    /// Seconds a missed start may still be dispatched, within the scheduler's window (default: the scheduler's).
    pub fn miss_grace_seconds(mut self, seconds: u32) -> Self {
        self.miss_grace_seconds = Some(seconds);
        self
    }

    /// Which run outcomes notify, and while a failure, miss or late condition persists, how often (seconds) to repeat the
    /// notification (`None`: notify once). Who is notified is set on the job in Tron, never by the declaration. Without this
    /// call the job's notification settings are left as they are.
    pub fn notifications<I>(mut self, events: I, reminder_interval_seconds: Option<u32>) -> Self
    where
        I: IntoIterator<Item = NotificationEvent>,
    {
        self.notifications = Some(JobDeclarationNotifications {
            events: events.into_iter().collect(),
            reminder_interval_seconds: reminder_interval_seconds.map(i64::from),
        });
        self
    }

    /// The wire declaration for the handler registered under `handler_key`.
    pub(crate) fn to_protocol(&self, handler_key: &str) -> protocol::JobDeclaration {
        protocol::JobDeclaration {
            name: self.name.clone(),
            handler_key: handler_key.to_owned(),
            cron: Some(self.cron.clone()),
            manual: None,
            time_zone: self.time_zone.clone(),
            overlap_policy: self.overlap_policy.clone(),
            retry_policy: self.retry_policy.as_ref().map(Retries::to_protocol),
            missed_run: self.missed_run.map(MissedRun::to_protocol),
            delivery_mode: self.delivery_mode.map(DeliveryMode::to_protocol),
            delivery_timeout_seconds: self.delivery_timeout_seconds.map(i64::from),
            lateness_threshold_seconds: self.lateness_threshold_seconds.map(i64::from),
            miss_grace_seconds: self.miss_grace_seconds.map(i64::from),
            notifications: self.notifications.clone(),
        }
    }
}

/// A declared job's retry policy: how many attempts a run gets, how long to wait between them, and which runner failures
/// are retried. Tron bounds every number; a value outside its bounds refuses the declaration as `setting_out_of_range`.
#[derive(Debug, Clone, PartialEq)]
pub struct Retries {
    max_attempts: u32,
    backoff: RetryBackoff,
    backoff_seconds: u32,
    max_backoff_seconds: u32,
    on_err: bool,
    on_accept_timeout: bool,
    on_disconnect: bool,
}

impl Retries {
    /// `max_attempts` attempts per run, the first one included, waiting `backoff_seconds` after the first failure and growing
    /// by `backoff` up to `max_backoff_seconds`. No failure is retried until one is named with the `on_*` methods.
    pub fn new(max_attempts: u32, backoff: RetryBackoff, backoff_seconds: u32, max_backoff_seconds: u32) -> Self {
        Self {
            max_attempts,
            backoff,
            backoff_seconds,
            max_backoff_seconds,
            on_err: false,
            on_accept_timeout: false,
            on_disconnect: false,
        }
    }

    /// Retry when the handler returns `Err`.
    pub fn on_err(mut self) -> Self {
        self.on_err = true;
        self
    }

    /// Retry when a delivery is not accepted in time.
    pub fn on_accept_timeout(mut self) -> Self {
        self.on_accept_timeout = true;
        self
    }

    /// Treat a runner disconnecting mid-run as a failed attempt and retry it.
    pub fn on_disconnect(mut self) -> Self {
        self.on_disconnect = true;
        self
    }

    fn to_protocol(&self) -> protocol::RetryPolicy {
        protocol::RetryPolicy {
            max_attempts: i64::from(self.max_attempts),
            backoff: self.backoff.clone(),
            backoff_seconds: i64::from(self.backoff_seconds),
            max_backoff_seconds: i64::from(self.max_backoff_seconds),
            on_err: self.on_err,
            on_accept_timeout: self.on_accept_timeout,
            on_disconnect: self.on_disconnect,
            // Webhook-only failures: Tron refuses a runner job's policy that names any of them.
            on_network_error: false,
            on_timeout: false,
            on_retryable_status: false,
            on_interrupted: false,
            record_response_excerpt: false,
            response_excerpt_max_bytes: UNUSED_RESPONSE_EXCERPT_MAX_BYTES,
        }
    }
}

/// What to do when no runner is available at a scheduled time.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MissedRun {
    /// Skip the occurrence.
    Skip,
    /// Hold the occurrence until a runner comes online, keeping at most `limit` of them.
    DeferredUntilRunner {
        /// How many missed occurrences are kept.
        limit: u32,
    },
}

impl MissedRun {
    fn to_protocol(self) -> MissedRunClass {
        match self {
            Self::Skip => MissedRunClass {
                policy: Policy::Skip,
                limit: None,
            },
            Self::DeferredUntilRunner { limit } => MissedRunClass {
                policy: Policy::DeferredUntilRunner,
                limit: Some(i64::from(limit)),
            },
        }
    }
}

/// How many connected runners each run goes to.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DeliveryMode {
    /// One runner.
    OneRunner,
    /// Every connected runner; the run succeeds once `minimum_success_count` of them report `Ok` (`None`: all of them).
    EveryConnected {
        /// How many `Ok` reports make the run succeed.
        minimum_success_count: Option<u32>,
    },
    /// At most `count` runners.
    AdvancedAtMost {
        /// The most runners a run goes to.
        count: u32,
    },
    /// At least `count` runners.
    AdvancedAtLeast {
        /// The fewest runners a run goes to.
        count: u32,
    },
}

impl DeliveryMode {
    fn to_protocol(self) -> DeliveryModeClass {
        let (mode, minimum_success_count, count) = match self {
            Self::OneRunner => (Mode::OneRunner, None, None),
            Self::EveryConnected { minimum_success_count } => (Mode::EveryConnected, minimum_success_count, None),
            Self::AdvancedAtMost { count } => (Mode::AdvancedAtMost, None, Some(count)),
            Self::AdvancedAtLeast { count } => (Mode::AdvancedAtLeast, None, Some(count)),
        };
        DeliveryModeClass {
            mode,
            minimum_success_count: minimum_success_count.map(i64::from),
            count: count.map(i64::from),
        }
    }
}

/// What the runner learned about its declarations from one announcement.
#[derive(Debug, Clone, PartialEq)]
pub(crate) enum Declarations {
    /// The runner declared no jobs.
    None,
    /// Tron answered each declaration.
    Answered(Vec<JobDeclarationResult>),
    /// Tron does not take declarations; the runner announced without them.
    Unsupported,
}

/// The log line for a server that does not take job declarations.
pub(crate) const DECLARATIONS_NOT_SUPPORTED: &str = "declarations not supported by this server";

/// Logs what Tron did with one declaration: refusals and conflicts at `warn` with their typed reason.
pub(crate) fn log_result(result: &JobDeclarationResult) {
    let JobDeclarationResult { name, outcome } = result;
    let JobDeclarationOutcome {
        job_id,
        status,
        reason,
        conflict,
    } = outcome;
    let job = job_id.as_deref().unwrap_or("-");
    match status {
        Status::Applied => log::info!("tron runner: declared job {name:?} applied (job {job})"),
        Status::Unchanged => log::debug!("tron runner: declared job {name:?} unchanged (job {job})"),
        Status::Refused => match reason {
            Some(reason) => log::warn!("tron runner: declared job {name:?} refused: {reason:?}"),
            None => log::warn!("tron runner: declared job {name:?} refused without a reason"),
        },
        Status::Conflict => match conflict {
            Some(conflict) => log::warn!(
                "tron runner: declared job {name:?} conflicts with another live declaration; job {job} keeps following {} (sdk {}, runner {})",
                conflict.pinned.declaration_hash,
                conflict.pinned.sdk_version.as_deref().unwrap_or("-"),
                conflict.pinned.runner_version.as_deref().unwrap_or("-"),
            ),
            None => log::warn!("tron runner: declared job {name:?} conflicts with another live declaration; job {job} is unchanged"),
        },
        // A newer Tron's outcome this SDK does not know: reported as sent, never a reason to drop the connection.
        Status::Unknown(status) => {
            log::warn!("tron runner: declared job {name:?} answered with an outcome this SDK does not know: {status} (job {job})")
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn a_declaration_with_only_name_and_cron_leaves_every_setting_to_tron() {
        let wire = JobDeclaration::new("nightly", "0 30 5 * * *").to_protocol("send-report");
        assert_eq!(
            serde_json::to_value(&wire).unwrap(),
            json!({"name": "nightly", "handler_key": "send-report", "cron": "0 30 5 * * *"})
        );
    }

    #[test]
    fn every_setting_is_sent_under_the_protocol_field_names() {
        let wire = JobDeclaration::new("nightly", "0 30 5 * * *")
            .time_zone("Europe/Stockholm")
            .overlap_policy(OverlapPolicy::QueueOne)
            .retry_policy(Retries::new(3, RetryBackoff::Exponential, 5, 60).on_err().on_disconnect())
            .missed_run(MissedRun::DeferredUntilRunner { limit: 2 })
            .delivery_mode(DeliveryMode::EveryConnected {
                minimum_success_count: Some(1),
            })
            .delivery_timeout_seconds(45)
            .lateness_threshold_seconds(120)
            .miss_grace_seconds(30)
            .notifications([NotificationEvent::Failed, NotificationEvent::Recovered], Some(3600))
            .to_protocol("send-report");
        assert_eq!(
            serde_json::to_value(&wire).unwrap(),
            json!({
                "name": "nightly",
                "handler_key": "send-report",
                "cron": "0 30 5 * * *",
                "time_zone": "Europe/Stockholm",
                "overlap_policy": "queue_one",
                "retry_policy": {
                    "max_attempts": 3, "backoff": "exponential", "backoff_seconds": 5, "max_backoff_seconds": 60,
                    "on_err": true, "on_accept_timeout": false, "on_disconnect": true,
                    "on_network_error": false, "on_timeout": false, "on_retryable_status": false, "on_interrupted": false,
                    "record_response_excerpt": false, "response_excerpt_max_bytes": 512
                },
                "missed_run": {"policy": "deferred_until_runner", "limit": 2},
                "delivery_mode": {"mode": "every_connected", "minimum_success_count": 1},
                "delivery_timeout_seconds": 45,
                "lateness_threshold_seconds": 120,
                "miss_grace_seconds": 30,
                "notifications": {"events": ["failed", "recovered"], "reminder_interval_seconds": 3600}
            })
        );
    }

    #[test]
    fn delivery_modes_carry_only_their_own_count() {
        let encode = |mode: DeliveryMode| serde_json::to_value(mode.to_protocol()).unwrap();
        assert_eq!(encode(DeliveryMode::OneRunner), json!({"mode": "one_runner"}));
        assert_eq!(
            encode(DeliveryMode::AdvancedAtMost { count: 2 }),
            json!({"mode": "advanced_at_most", "count": 2})
        );
        assert_eq!(
            encode(DeliveryMode::AdvancedAtLeast { count: 3 }),
            json!({"mode": "advanced_at_least", "count": 3})
        );
        assert_eq!(
            encode(DeliveryMode::EveryConnected {
                minimum_success_count: None
            }),
            json!({"mode": "every_connected"})
        );
        assert_eq!(
            serde_json::to_value(MissedRun::Skip.to_protocol()).unwrap(),
            json!({"policy": "skip"})
        );
    }
}
