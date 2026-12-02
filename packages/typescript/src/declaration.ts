// Jobs declared in code, beside the handler that runs them.
import type {
  DeliveryModeObject,
  JobDeclaration as WireJobDeclaration,
  JobDeclarationResult,
  MissedRunObject,
  Mode,
  NotificationEvent,
  OverlapPolicy,
  Policy,
  RetryBackoff,
  RetryPolicy,
} from "./generated/protocol.ts";

/** The most job declarations one announcement may carry. Tron rejects a larger announcement as a whole. */
export const MAX_JOB_DECLARATIONS = 128;

/** Logged once per runner, as a warning, when Tron does not take job declarations. */
export const DECLARATIONS_NOT_SUPPORTED = "declarations not supported by this server";

// Response excerpts are a webhook-job setting runner jobs never use; Tron still validates the value, so the SDK sends
// Tron's own default.
const UNUSED_RESPONSE_EXCERPT_MAX_BYTES = 512;

/**
 * A declared job's retry policy: attempts per run, the wait between them, and which runner failures are retried.
 *
 * `maxAttempts` counts the first attempt. The first wait is `backoffSeconds` and grows by `backoff` up to
 * `maxBackoffSeconds`. No failure is retried unless named: `onErr` (the handler returned `err`), `onAcceptTimeout` (a
 * delivery was not accepted in time), `onDisconnect` (the runner disconnected mid-run). Tron bounds every number; a value
 * outside its bounds refuses the declaration as `setting_out_of_range`.
 */
export interface Retries {
  maxAttempts: number;
  backoff: RetryBackoff;
  backoffSeconds: number;
  maxBackoffSeconds: number;
  onErr?: boolean;
  onAcceptTimeout?: boolean;
  onDisconnect?: boolean;
}

/** What to do when no runner is available at a scheduled time: skip the run, or hold up to `limit` runs until one comes online. */
export type MissedRun =
  | { policy: Extract<Policy, "skip"> }
  | { policy: Extract<Policy, "deferred_until_runner">; limit: number };

/**
 * How many connected runners each run goes to: one; every connected runner (succeeding once `minimumSuccessCount`
 * report `ok`, all of them when omitted); at most `count`; or at least `count`.
 */
export type DeliveryMode =
  | { mode: Extract<Mode, "one_runner"> }
  | { mode: Extract<Mode, "every_connected">; minimumSuccessCount?: number }
  | { mode: Extract<Mode, "advanced_at_most" | "advanced_at_least">; count: number };

/**
 * Which run outcomes notify and, while a failure, miss or late condition persists, how often (seconds) to repeat the
 * notification (omitted: notify once). Who is notified is set on the job in Tron, never by the declaration.
 */
export interface Notifications {
  events: readonly NotificationEvent[];
  reminderIntervalSeconds?: number;
}

/**
 * A scheduled job declared beside its handler (`runner.handle(key, handler, job)`).
 *
 * Tron creates the job on the runner's announcement, keeps it matching the declaration on every reconnect, and marks it
 * as managed by code. `name` is unique among the runner's declarations; `cron` has a seconds field (`"0 30 5 * * *"`).
 * Every setting left out takes Tron's default for a declared job: UTC, overlapping runs allowed, no retries, one runner
 * per run, a missed run skipped, Tron's delivery timeout and lateness threshold, and the notification settings the job
 * already has.
 */
export interface JobDeclaration {
  name: string;
  cron: string;
  /** IANA time-zone name the cron expression is read in, such as `Europe/Stockholm`. */
  timeZone?: string;
  /** What to do when an occurrence is due while an earlier run is still active. */
  overlapPolicy?: OverlapPolicy;
  retries?: Retries;
  missedRun?: MissedRun;
  deliveryMode?: DeliveryMode;
  /** Seconds a runner has to accept a delivery before it counts as failed to deliver. */
  deliveryTimeoutSeconds?: number;
  /** Seconds after the scheduled time a result counts as late. */
  latenessThresholdSeconds?: number;
  /** Seconds a missed start may still be dispatched, within the scheduler's window. */
  missGraceSeconds?: number;
  notifications?: Notifications;
}

/** The wire declaration of `job` for the handler registered under `handlerKey`. Settings left out are omitted. */
export function toWireDeclaration(handlerKey: string, job: JobDeclaration): WireJobDeclaration {
  return {
    name: job.name,
    handler_key: handlerKey,
    cron: job.cron,
    ...(job.timeZone === undefined ? {} : { time_zone: job.timeZone }),
    ...(job.overlapPolicy === undefined ? {} : { overlap_policy: job.overlapPolicy }),
    ...(job.retries === undefined ? {} : { retry_policy: wireRetries(job.retries) }),
    ...(job.missedRun === undefined ? {} : { missed_run: wireMissedRun(job.missedRun) }),
    ...(job.deliveryMode === undefined ? {} : { delivery_mode: wireDeliveryMode(job.deliveryMode) }),
    ...(job.deliveryTimeoutSeconds === undefined ? {} : { delivery_timeout_seconds: job.deliveryTimeoutSeconds }),
    ...(job.latenessThresholdSeconds === undefined ? {} : { lateness_threshold_seconds: job.latenessThresholdSeconds }),
    ...(job.missGraceSeconds === undefined ? {} : { miss_grace_seconds: job.missGraceSeconds }),
    ...(job.notifications === undefined
      ? {}
      : {
          notifications: {
            events: [...job.notifications.events],
            ...(job.notifications.reminderIntervalSeconds === undefined
              ? {}
              : { reminder_interval_seconds: job.notifications.reminderIntervalSeconds }),
          },
        }),
  };
}

function wireRetries(retries: Retries): RetryPolicy {
  return {
    max_attempts: retries.maxAttempts,
    backoff: retries.backoff,
    backoff_seconds: retries.backoffSeconds,
    max_backoff_seconds: retries.maxBackoffSeconds,
    on_err: retries.onErr ?? false,
    on_accept_timeout: retries.onAcceptTimeout ?? false,
    on_disconnect: retries.onDisconnect ?? false,
    // Webhook-only failures: Tron refuses a runner job's policy that names any of them.
    on_interrupted: false,
    on_network_error: false,
    on_retryable_status: false,
    on_timeout: false,
    record_response_excerpt: false,
    response_excerpt_max_bytes: UNUSED_RESPONSE_EXCERPT_MAX_BYTES,
  };
}

function wireMissedRun(missedRun: MissedRun): MissedRunObject {
  switch (missedRun.policy) {
    case "skip":
      return { policy: missedRun.policy };
    case "deferred_until_runner":
      return { policy: missedRun.policy, limit: missedRun.limit };
  }
}

function wireDeliveryMode(deliveryMode: DeliveryMode): DeliveryModeObject {
  switch (deliveryMode.mode) {
    case "one_runner":
      return { mode: deliveryMode.mode };
    case "every_connected":
      return {
        mode: deliveryMode.mode,
        ...(deliveryMode.minimumSuccessCount === undefined ? {} : { minimum_success_count: deliveryMode.minimumSuccessCount }),
      };
    case "advanced_at_most":
    case "advanced_at_least":
      return { mode: deliveryMode.mode, count: deliveryMode.count };
  }
}

/** Where the runner writes what Tron did with its declarations. Pass `console` to see every line. */
export interface RunnerLogger {
  debug(message: string): void;
  info(message: string): void;
  warn(message: string): void;
}

/**
 * The logger used when none is given: warnings (refusals, conflicts, no declaration support) go to stderr through
 * `console.warn`; `applied` and `unchanged` are not written, so a runner's stdout stays its own.
 */
export const WARNINGS_ONLY: RunnerLogger = {
  debug: () => {},
  info: () => {},
  warn: (message) => console.warn(message),
};

/** Logs what Tron did with one declaration: a refusal or conflict as a warning, with its typed reason. */
export function logDeclarationResult(logger: RunnerLogger, result: JobDeclarationResult): void {
  const name = JSON.stringify(result.name);
  const { outcome } = result;
  const job = outcome.job_id ?? "-";
  switch (outcome.status) {
    case "applied":
      logger.info(`[tron-runner] declared job ${name} applied (job ${job})`);
      return;
    case "unchanged":
      logger.debug(`[tron-runner] declared job ${name} unchanged (job ${job})`);
      return;
    case "refused":
      logger.warn(
        outcome.reason === undefined
          ? `[tron-runner] declared job ${name} refused without a reason`
          : `[tron-runner] declared job ${name} refused: ${outcome.reason}`,
      );
      return;
    case "conflict": {
      const pinned = outcome.conflict?.pinned;
      logger.warn(
        pinned === undefined
          ? `[tron-runner] declared job ${name} conflicts with another live declaration; job ${job} is unchanged`
          : `[tron-runner] declared job ${name} conflicts with another live declaration; job ${job} keeps following ` +
              `${pinned.declaration_hash} (sdk ${pinned.sdk_version ?? "-"}, runner ${pinned.runner_version ?? "-"})`,
      );
      return;
    }
    default:
      // A newer Tron's outcome this SDK does not know: reported as sent, never a reason to drop the connection.
      logger.warn(`[tron-runner] declared job ${name} answered with an outcome this SDK does not know: ${outcome.status} (job ${job})`);
      return;
  }
}
