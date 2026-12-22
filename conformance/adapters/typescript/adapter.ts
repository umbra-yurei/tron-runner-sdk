// Exposes the @cruma-io/tron-runner package to the conformance suite. It uses only the package's public
// API (handlers, events, secret store, report/stop), and decodes the harness's commands with the generated
// adapter-protocol bindings.
import { createInterface } from "node:readline";
import { setTimeout as sleep } from "node:timers/promises";
import { decodeCommand, encodeLine, type AdapterEvent } from "../../adapter-codec.ts";
import {
  AcceptRefusedError,
  AnnouncementRejectedError,
  AuthenticationFailedError,
  err,
  FileSecretStore,
  ok,
  PROTOCOL_VERSION,
  ReportRejectedError,
  Runner,
  SDK_VERSION,
  UnknownHandlerError,
  UnreachableError,
  type DeliveryMode,
  type JobDeclaration,
  type MissedRun,
  type SecretStore,
} from "../../../packages/typescript/src/index.ts";
import { RUNNER_CHANNEL_ADDRESS } from "../../../packages/typescript/src/generated/protocol-version.ts";
import type {
  DeliveryModeObject,
  HandlerScript,
  JobDeclaration as WireJobDeclaration,
  MissedRunObject,
  SecretStoreConfig,
  StartCommand,
} from "../../../packages/typescript/src/generated/protocol.ts";

function emit(event: AdapterEvent): void {
  process.stdout.write(encodeLine(event));
}

function fail(error: unknown): void {
  emit({ type: "error", message: error instanceof Error ? error.message : String(error) });
}

function secretStoreFor(config: SecretStoreConfig): SecretStore {
  const base = new FileSecretStore(config.directory);
  switch (config.kind) {
    case "file":
      return base;
    case "tampered":
      return {
        save: (deliveryId, secret) => base.save(deliveryId, secret),
        load: async (deliveryId) => (await base.load(deliveryId))?.concat("-tampered"),
        remove: (deliveryId) => base.remove(deliveryId),
        pending: () => base.pending(),
      };
    case "retaining":
      return {
        save: (deliveryId, secret) => base.save(deliveryId, secret),
        load: (deliveryId) => base.load(deliveryId),
        remove: () => {},
        pending: () => base.pending(),
      };
  }
}

// The harness passes the runner channel's full WebSocket URL; the SDK takes Tron's base URL and adds the path itself.
function baseUrl(runnerUrl: string): string {
  const url = new URL(runnerUrl);
  if (url.pathname.endsWith(RUNNER_CHANNEL_ADDRESS)) url.pathname = url.pathname.slice(0, -RUNNER_CHANNEL_ADDRESS.length);
  return url.toString();
}

function build(command: StartCommand): Runner {
  const runner = new Runner({
    url: baseUrl(command.tron_url),
    token: command.token,
    secretStore: secretStoreFor(command.secret_store),
    concurrencyCapacity: command.concurrency_capacity,
    ...(command.display_name ? { displayName: command.display_name } : {}),
    ...(command.runner_version ? { runnerVersion: command.runner_version } : {}),
    ...(command.labels === undefined ? {} : { labels: command.labels }),
  });
  for (const script of command.handlers) {
    const job = script.declaration === undefined || script.declaration === null ? undefined : declaration(script.declaration);
    runner.handle(script.handler_key, async (delivery) => {
      emit({
        type: "handler_invoked",
        handler_key: script.handler_key,
        delivery_id: delivery.deliveryId,
        run_id: delivery.runId,
        job_id: delivery.jobId,
        job_name: delivery.jobName,
      });
      await sleep(script.delay_ms);
      return scriptedOutcome(script);
    }, job);
  }
  runner.on("connected", (session) => emit({ type: "connected", session_id: session.sessionId }));
  runner.on("deliveryAccepted", (delivery) => emit({ type: "delivery_accepted", delivery_id: delivery.deliveryId }));
  runner.on("reportRecorded", (receipt) => emit({ type: "report_recorded", delivery_id: receipt.deliveryId, late: receipt.late }));
  runner.on("error", (error) => {
    if (error instanceof AcceptRefusedError) emit({ type: "accept_refused", delivery_id: error.deliveryId, reason: error.reason });
    else if (error instanceof ReportRejectedError) emit({ type: "report_rejected", delivery_id: error.deliveryId, reason: error.reason });
    else if (error instanceof UnknownHandlerError) emit({ type: "unknown_handler", delivery_id: error.deliveryId, handler_key: error.handlerKey });
    else fail(error);
  });
  return runner;
}

function missedRun(wire: MissedRunObject): MissedRun {
  return wire.policy === "skip" ? { policy: wire.policy } : { policy: wire.policy, limit: wire.limit ?? 0 };
}

function deliveryMode(wire: DeliveryModeObject): DeliveryMode {
  switch (wire.mode) {
    case "one_runner":
      return { mode: wire.mode };
    case "every_connected":
      return {
        mode: wire.mode,
        ...(wire.minimum_success_count === undefined || wire.minimum_success_count === null ? {} : { minimumSuccessCount: wire.minimum_success_count }),
      };
    case "advanced_at_most":
    case "advanced_at_least":
      return { mode: wire.mode, count: wire.count ?? 0 };
  }
}

/** The harness's wire declaration, rebuilt through the SDK's public `JobDeclaration`. */
function declaration(wire: WireJobDeclaration): JobDeclaration {
  const retry = wire.retry_policy;
  if (wire.cron === undefined || wire.cron === null) throw new Error("this SDK adapter does not expose manual declarations");
  return {
    name: wire.name,
    cron: wire.cron,
    ...(wire.time_zone === undefined || wire.time_zone === null ? {} : { timeZone: wire.time_zone }),
    ...(wire.overlap_policy === undefined ? {} : { overlapPolicy: wire.overlap_policy }),
    ...(retry === undefined
      ? {}
      : {
          retries: {
            maxAttempts: retry.max_attempts,
            backoff: retry.backoff,
            backoffSeconds: retry.backoff_seconds,
            maxBackoffSeconds: retry.max_backoff_seconds,
            onErr: retry.on_err,
            onAcceptTimeout: retry.on_accept_timeout,
            onDisconnect: retry.on_disconnect,
          },
        }),
    ...(wire.missed_run === undefined || wire.missed_run === null ? {} : { missedRun: missedRun(wire.missed_run) }),
    ...(wire.delivery_mode === undefined || wire.delivery_mode === null ? {} : { deliveryMode: deliveryMode(wire.delivery_mode) }),
    ...(wire.delivery_timeout_seconds === undefined || wire.delivery_timeout_seconds === null ? {} : { deliveryTimeoutSeconds: wire.delivery_timeout_seconds }),
    ...(wire.lateness_threshold_seconds === undefined || wire.lateness_threshold_seconds === null
      ? {}
      : { latenessThresholdSeconds: wire.lateness_threshold_seconds }),
    ...(wire.miss_grace_seconds === undefined || wire.miss_grace_seconds === null ? {} : { missGraceSeconds: wire.miss_grace_seconds }),
    ...(wire.notifications === undefined || wire.notifications === null
      ? {}
      : {
          notifications: {
            events: wire.notifications.events,
            ...(wire.notifications.reminder_interval_seconds === undefined || wire.notifications.reminder_interval_seconds === null
              ? {}
              : { reminderIntervalSeconds: wire.notifications.reminder_interval_seconds }),
          },
        }),
  };
}

function scriptedOutcome(script: HandlerScript) {
  return script.outcome === "reply_ok" ? ok(script.message) : err(script.message);
}

async function connect(runner: Runner): Promise<void> {
  try {
    await runner.start();
  } catch (error) {
    if (error instanceof AuthenticationFailedError || error instanceof AnnouncementRejectedError || error instanceof UnreachableError) {
      emit({ type: "connect_failed", reason: error.kind });
    } else {
      fail(error);
    }
  }
}

function requireRunner(candidate: Runner | undefined): Runner {
  if (!candidate) throw new Error("no start command was received");
  return candidate;
}

emit({ type: "ready", sdk_version: SDK_VERSION, protocol_version: PROTOCOL_VERSION });

let runner: Runner | undefined;
for await (const line of createInterface({ input: process.stdin })) {
  try {
    const command = decodeCommand(line);
    switch (command.type) {
      case "start":
        runner = build(command);
        await connect(runner);
        break;
      case "report_pending": {
        const pending = requireRunner(runner).reportPending(command.delivery_id, command.outcome);
        // Recorded reports arrive through the `reportRecorded` event; only a rejection needs translating here.
        pending.catch((error: unknown) => {
          if (error instanceof ReportRejectedError) emit({ type: "report_rejected", delivery_id: error.deliveryId, reason: error.reason });
          else fail(error);
        });
        break;
      }
      case "checkpoint":
        throw new Error("this SDK adapter does not expose run state");
      case "list_pending":
        emit({ type: "pending", delivery_ids: await requireRunner(runner).pendingDeliveries() });
        break;
      case "stop":
        await requireRunner(runner).stop();
        emit({ type: "stopped" });
        process.exit(0);
    }
  } catch (error) {
    fail(error);
  }
}
