// The conformance cases every SDK adapter must pass. Each runs against a real Tron
// (Postgres + the real runner WebSocket) as its own dev user. None of them tests
// Tron's capacity-aware dispatch.
import { declared, handler, ScenarioContext } from "./context.ts";
import type { DeliveryState } from "./tron-client.ts";
import type { AdapterCapability, JobDeclaration } from "../packages/typescript/src/generated/protocol.ts";
import { PROTOCOL_VERSION } from "../packages/typescript/src/generated/protocol-version.ts";

export interface Scenario {
  name: string;
  /**
   * The adapter capability this scenario needs. It runs only for adapters whose registration declares it and is
   * reported as skipped by capability for the rest.
   */
  requires?: AdapterCapability;
  /**
   * Runs only against a Tron that does not support this capability, and is reported as skipped by capability against one
   * that does. Without it, a scenario that `requires` a capability also needs the Tron under test to support it.
   */
  serverLacks?: AdapterCapability;
  run(context: ScenarioContext): Promise<void>;
}

const RUN_TIMEOUT_MS = 30_000;
// A manual run is pushed on Tron's next scheduler tick (5 s), and a run whose delivery window closed before that tick is never
// pushed at all, so the window must outlast a tick and the held accept must outlast the window.
const DELIVERY_TIMEOUT_SHORT_SECONDS = 8;
const ACCEPT_HELD_MS = 10_000;
const UNREGISTERED_HANDLER_KEY = "handler-nobody-registered";
const REFUSAL_WAIT_MS = 30_000;
const NEVER_FINISHES_MS = 600_000;
const DRAIN_HANDLER_MS = 300;
const ACK_HELD_MS = 1_500;
const UNREACHABLE_URL = "ws://127.0.0.1:1/";
const PROD_LABEL = "env=prod";
const TEST_LABEL = "env=test";
const LABELLED_HANDLER_KEY = "labelled-handler";
const DECLARED_HANDLER_KEY = "declared-handler";
const DECLARED_JOB_NAME = "declared-nightly";
const DECLARED_MESSAGE = "declared ok";
const DECLARED_CRON = "0 30 5 * * *";
const MANUAL_DECLARED_HANDLER_KEY = "manual-declared-handler";
const MANUAL_DECLARED_JOB_NAME = "declared-on-demand";
const MANUAL_DECLARED_MESSAGE = "manual declaration ok";
const DECLARED_TIME_ZONE = "Europe/Stockholm";
const DECLARED_DELIVERY_TIMEOUT_SECONDS = 30;
const DECLARED_LATENESS_THRESHOLD_SECONDS = 600;
const REFUSED_HANDLER_KEY = "refused-declaration-handler";
const REFUSED_JOB_NAME = "refused-declaration";
const REFUSED_CRON = "not a cron";
const SERVED_HANDLER_KEY = "served-declaration-handler";
const SERVED_JOB_NAME = "served-declaration";
const SERVED_MESSAGE = "served ok";
const HAND_JOB_NAME = "hand-made job for the refused handler";
const HAND_MESSAGE = "hand job ok";
const FALLBACK_HANDLER_KEY = "fallback-declaration-handler";
const FALLBACK_JOB_NAME = "fallback-declaration";
const FALLBACK_MESSAGE = "served without declarations";
const FUTURE_HANDLER_KEY = "future-outcome-handler";
const FUTURE_JOB_NAME = "future-outcome";
const FUTURE_REFUSED_HANDLER_KEY = "future-refusal-handler";
const FUTURE_REFUSED_JOB_NAME = "future-refusal";
const FUTURE_MESSAGE = "served despite an unknown outcome";
// Values a newer Tron may send that no SDK knows: Tron adds outcomes and refusal reasons without a new protocol version.
const FUTURE_STATUS = "superseded_by_a_newer_tron";
const FUTURE_REASON = "refused_by_a_newer_tron";
const DECLARATION_WAIT_MS = 15_000;

function declaration(name: string, handlerKey: string, cron: string): JobDeclaration {
  return {
    name,
    handler_key: handlerKey,
    cron,
    time_zone: DECLARED_TIME_ZONE,
    overlap_policy: "skip",
    notifications: { events: ["failed"] },
    retry_policy: {
      max_attempts: 3,
      backoff: "exponential",
      backoff_seconds: 5,
      max_backoff_seconds: 60,
      on_err: true,
      on_accept_timeout: false,
      on_disconnect: false,
      on_network_error: false,
      on_timeout: false,
      on_retryable_status: false,
      on_interrupted: false,
      record_response_excerpt: false,
      response_excerpt_max_bytes: 512,
    },
    delivery_timeout_seconds: DECLARED_DELIVERY_TIMEOUT_SECONDS,
    lateness_threshold_seconds: DECLARED_LATENESS_THRESHOLD_SECONDS,
  };
}

function check(condition: boolean, message: string): void {
  if (!condition) throw new Error(message);
}

function checkEqual<T>(actual: T, expected: T, what: string): void {
  if (actual !== expected) throw new Error(`${what}: expected ${JSON.stringify(expected)}, got ${JSON.stringify(actual)}`);
}

export const scenarios: Scenario[] = [
  {
    name: "authenticates with a worker key and announces",
    async run(context) {
      const user = context.newUser();
      const token = await user.createWorkerKey("auth");
      const adapter = await context.launch({ token, handlers: [handler("auth-handler", "reply_ok", "ok")] });
      checkEqual(adapter.ready?.protocol_version, PROTOCOL_VERSION, "the SDK's supported protocol version");
      await adapter.expect("connected");
    },
  },
  {
    name: "reports a typed failure for a bad token and for an unreachable Tron",
    async run(context) {
      const rejected = await context.launch({ token: "not-a-worker-token", handlers: [handler("bad-token", "reply_ok", "ok")] });
      checkEqual((await rejected.expect("connect_failed")).reason, "authentication_failed", "bad token");
      const user = context.newUser();
      const token = await user.createWorkerKey("unreachable");
      const unreachable = await context.launch({ token, tronUrl: UNREACHABLE_URL, handlers: [handler("down", "reply_ok", "ok")] });
      checkEqual((await unreachable.expect("connect_failed")).reason, "unreachable", "unreachable Tron");
    },
  },
  {
    name: "reconnects after the connection drops and still receives work",
    async run(context) {
      const user = context.newUser();
      const token = await user.createWorkerKey("reconnect");
      const proxy = await context.proxy();
      const adapter = await context.launch({ token, tronUrl: proxy.url, handlers: [handler("reconnect-handler", "reply_ok", "back")] });
      const first = await adapter.expect("connected");
      proxy.dropConnections();
      const second = await adapter.expect("connected");
      check(first.session_id !== second.session_id, "a reconnect must be a new Tron session");
      const jobId = await user.createRunnerJob({ name: "reconnect", handlerKey: "reconnect-handler" });
      const run = await user.triggerRun(jobId);
      await adapter.expect("handler_invoked", (event) => event.run_id === run.id);
      await adapter.expect("report_recorded");
      await user.waitForRun(jobId, run.id, ["succeeded"], RUN_TIMEOUT_MS);
    },
  },
  {
    name: "delivers work only to the runner that announced the job's handler",
    async run(context) {
      const user = context.newUser();
      const matching = await context.connect({ token: await user.createWorkerKey("matching"), handlers: [handler("wanted", "reply_ok", "mine")] });
      const other = await context.connect({ token: await user.createWorkerKey("other"), handlers: [handler("unrelated", "reply_ok", "wrong")] });
      const jobId = await user.createRunnerJob({ name: "filtered", handlerKey: "wanted" });
      const run = await user.triggerRun(jobId);
      const invoked = await matching.expect("handler_invoked", (event) => event.run_id === run.id);
      checkEqual(invoked.handler_key, "wanted", "the invoked handler");
      checkEqual(invoked.job_id, jobId, "the delivered job");
      await matching.expect("report_recorded");
      await user.waitForRun(jobId, run.id, ["succeeded"], RUN_TIMEOUT_MS);
      await other.expectNone("handler_invoked");
    },
  },
  {
    name: "routes each delivery to the handler registered for its handler key",
    async run(context) {
      const user = context.newUser();
      const adapter = await context.connect({
        token: await user.createWorkerKey("routing"),
        handlers: [handler("route-a", "reply_ok", "answer from a"), handler("route-b", "reply_ok", "answer from b")],
      });
      const jobA = await user.createRunnerJob({ name: "route a", handlerKey: "route-a" });
      const jobB = await user.createRunnerJob({ name: "route b", handlerKey: "route-b" });
      const runA = await user.triggerRun(jobA);
      const runB = await user.triggerRun(jobB);
      const invokedA = await adapter.expect("handler_invoked", (event) => event.run_id === runA.id);
      const invokedB = await adapter.expect("handler_invoked", (event) => event.run_id === runB.id);
      checkEqual(invokedA.handler_key, "route-a", "the handler invoked for the first job");
      checkEqual(invokedB.handler_key, "route-b", "the handler invoked for the second job");
      const finishedA = await user.waitForRun(jobA, runA.id, ["succeeded"], RUN_TIMEOUT_MS);
      const finishedB = await user.waitForRun(jobB, runB.id, ["succeeded"], RUN_TIMEOUT_MS);
      checkEqual(finishedA.deliveries[0]?.outcome_message, "answer from a", "the first run's recorded message");
      checkEqual(finishedB.deliveries[0]?.outcome_message, "answer from b", "the second run's recorded message");
    },
  },
  {
    name: "accepts a delivery and reports Ok",
    async run(context) {
      const user = context.newUser();
      const adapter = await context.connect({ token: await user.createWorkerKey("ok"), handlers: [handler("ok-handler", "reply_ok", "all done")] });
      const jobId = await user.createRunnerJob({ name: "ok", handlerKey: "ok-handler" });
      const run = await user.triggerRun(jobId);
      const accepted = await adapter.expect("delivery_accepted");
      const recorded = await adapter.expect("report_recorded", (event) => event.delivery_id === accepted.delivery_id);
      checkEqual(recorded.late, false, "a prompt report is not late");
      const finished = await user.waitForRun(jobId, run.id, ["succeeded"], RUN_TIMEOUT_MS);
      const delivery = finished.deliveries.find((candidate) => candidate.id === accepted.delivery_id);
      checkEqual(delivery?.outcome, "ok", "the recorded outcome");
      checkEqual(delivery?.outcome_message, "all done", "the recorded message");
      checkEqual<DeliveryState | undefined>(delivery?.state, "succeeded", "the delivery state");
    },
  },
  {
    name: "accepts a delivery and reports Err",
    async run(context) {
      const user = context.newUser();
      const adapter = await context.connect({ token: await user.createWorkerKey("err"), handlers: [handler("err-handler", "reply_err", "it broke")] });
      const jobId = await user.createRunnerJob({ name: "err", handlerKey: "err-handler" });
      const run = await user.triggerRun(jobId);
      const accepted = await adapter.expect("delivery_accepted");
      await adapter.expect("report_recorded", (event) => event.delivery_id === accepted.delivery_id);
      const finished = await user.waitForRun(jobId, run.id, ["failed"], RUN_TIMEOUT_MS);
      const delivery = finished.deliveries.find((candidate) => candidate.id === accepted.delivery_id);
      checkEqual(delivery?.outcome, "err", "the recorded outcome");
      checkEqual(delivery?.outcome_message, "it broke", "the recorded message");
    },
  },
  {
    name: "reports an accepted delivery after the process restarts",
    async run(context) {
      const user = context.newUser();
      const token = await user.createWorkerKey("restart");
      const directory = context.scratchDirectory();
      const first = await context.connect({
        token,
        secretDirectory: directory,
        handlers: [handler("restart-handler", "reply_ok", "never sent", NEVER_FINISHES_MS)],
      });
      const jobId = await user.createRunnerJob({ name: "restart", handlerKey: "restart-handler" });
      const run = await user.triggerRun(jobId);
      const accepted = await first.expect("delivery_accepted");
      await first.kill();
      const second = await context.connect({
        token,
        secretDirectory: directory,
        handlers: [handler("restart-handler", "reply_ok", "unused")],
      });
      second.send({ type: "list_pending" });
      const pending = await second.expect("pending");
      check(pending.delivery_ids.includes(accepted.delivery_id), "the restarted SDK must still hold the accepted delivery's secret");
      second.send({ type: "report_pending", delivery_id: accepted.delivery_id, outcome: { ok: "after restart" } });
      await second.expect("report_recorded", (event) => event.delivery_id === accepted.delivery_id);
      const finished = await user.waitForRun(jobId, run.id, ["succeeded"], RUN_TIMEOUT_MS);
      checkEqual(finished.deliveries.find((candidate) => candidate.id === accepted.delivery_id)?.outcome_message, "after restart", "the recorded message");
      second.send({ type: "list_pending" });
      checkEqual((await second.expect("pending")).delivery_ids.length, 0, "deliveries still pending after a recorded report");
    },
  },
  {
    name: "surfaces a wrong delivery secret as a typed rejection",
    async run(context) {
      const user = context.newUser();
      const adapter = await context.connect({
        token: await user.createWorkerKey("tampered"),
        secretStore: "tampered",
        handlers: [handler("tampered-handler", "reply_ok", "x")],
      });
      const jobId = await user.createRunnerJob({ name: "tampered", handlerKey: "tampered-handler" });
      await user.triggerRun(jobId);
      const rejected = await adapter.expect("report_rejected");
      checkEqual(rejected.reason, "wrong_secret", "the rejection");
    },
  },
  {
    name: "surfaces a second report for a finished delivery as a typed rejection",
    async run(context) {
      const user = context.newUser();
      const adapter = await context.connect({
        token: await user.createWorkerKey("retaining"),
        secretStore: "retaining",
        handlers: [handler("retaining-handler", "reply_ok", "first")],
      });
      const jobId = await user.createRunnerJob({ name: "retaining", handlerKey: "retaining-handler" });
      await user.triggerRun(jobId);
      const accepted = await adapter.expect("delivery_accepted");
      await adapter.expect("report_recorded", (event) => event.delivery_id === accepted.delivery_id);
      adapter.send({ type: "report_pending", delivery_id: accepted.delivery_id, outcome: { ok: "second" } });
      const rejected = await adapter.expect("report_rejected");
      checkEqual(rejected.reason, "not_in_flight", "the rejection");
    },
  },
  {
    name: "surfaces an accept that arrives after the delivery timeout as a typed refusal",
    async run(context) {
      const user = context.newUser();
      const token = await user.createWorkerKey("late-accept");
      const proxy = await context.proxy({ holdRunnerFrame: (kind) => (kind === "accept" ? ACCEPT_HELD_MS : 0) });
      const adapter = await context.connect({ token, tronUrl: proxy.url, handlers: [handler("late-handler", "reply_ok", "x")] });
      const jobId = await user.createRunnerJob({
        name: "late-accept",
        handlerKey: "late-handler",
        deliveryTimeoutSeconds: DELIVERY_TIMEOUT_SHORT_SECONDS,
      });
      await user.triggerRun(jobId);
      const refused = await adapter.expect("accept_refused", () => true, REFUSAL_WAIT_MS);
      checkEqual(refused.reason, "delivery_timed_out", "the refusal");
      await adapter.expectNone("handler_invoked", 500);
    },
  },
  {
    name: "surfaces a delivery for a handler key it has no handler for as a typed unknown_handler",
    async run(context) {
      const user = context.newUser();
      const token = await user.createWorkerKey("unknown-handler");
      // Tron only pushes a key the runner announced, so the proxy renames the key in the work frame on its way to the runner.
      const proxy = await context.proxy({ rewriteWork: (frame) => ({ ...frame, handler_key: UNREGISTERED_HANDLER_KEY }) });
      const adapter = await context.connect({ token, tronUrl: proxy.url, handlers: [handler("registered-handler", "reply_ok", "x")] });
      const jobId = await user.createRunnerJob({ name: "unknown-handler", handlerKey: "registered-handler" });
      await user.triggerRun(jobId);
      const unknown = await adapter.expect("unknown_handler");
      checkEqual(unknown.handler_key, UNREGISTERED_HANDLER_KEY, "the key the SDK reports");
      await adapter.expectNone("handler_invoked", 500);
      await adapter.expectNone("delivery_accepted", 500);
    },
  },
  {
    name: "drains in-flight work and its report acknowledgement on stop, then exits",
    async run(context) {
      const user = context.newUser();
      const token = await user.createWorkerKey("drain");
      // Tron's answer to the report is held back, so `stopped` before it would be a premature exit.
      const proxy = await context.proxy({ holdServerFrame: (kind) => (kind === "report_recorded" ? ACK_HELD_MS : 0) });
      const adapter = await context.connect({
        token,
        tronUrl: proxy.url,
        handlers: [handler("drain-handler", "reply_ok", "drained", DRAIN_HANDLER_MS)],
      });
      const jobId = await user.createRunnerJob({ name: "drain", handlerKey: "drain-handler" });
      const run = await user.triggerRun(jobId);
      await adapter.expect("handler_invoked", (event) => event.run_id === run.id);
      const stopRequestedAt = Date.now();
      await adapter.stop();
      const stoppedAfterMs = Date.now() - stopRequestedAt;
      const recorded = adapter.events.findIndex((event) => event.type === "report_recorded");
      const stopped = adapter.events.findIndex((event) => event.type === "stopped");
      check(recorded !== -1 && recorded < stopped, "`stopped` must follow the report acknowledgement");
      check(stoppedAfterMs >= ACK_HELD_MS, `stop returned after ${stoppedAfterMs}ms, before the held acknowledgement (${ACK_HELD_MS}ms)`);
      await user.waitForRun(jobId, run.id, ["succeeded"], RUN_TIMEOUT_MS);
    },
  },
  {
    name: "delivers a job requiring a label only to the runner announcing it",
    async run(context) {
      const user = context.newUser();
      const prod = await context.connect({
        token: await user.createWorkerKey("prod", [PROD_LABEL]),
        labels: [PROD_LABEL],
        handlers: [handler(LABELLED_HANDLER_KEY, "reply_ok", "ran in prod")],
      });
      const test = await context.connect({
        token: await user.createWorkerKey("test", [TEST_LABEL]),
        labels: [TEST_LABEL],
        handlers: [handler(LABELLED_HANDLER_KEY, "reply_ok", "ran in test")],
      });
      const prodJob = await user.createRunnerJob({ name: "prod only", handlerKey: LABELLED_HANDLER_KEY, requiredLabels: [PROD_LABEL] });
      const prodRun = await user.triggerRun(prodJob);
      await prod.expect("handler_invoked", (event) => event.run_id === prodRun.id);
      await prod.expect("report_recorded");
      const finished = await user.waitForRun(prodJob, prodRun.id, ["succeeded"], RUN_TIMEOUT_MS);
      checkEqual(finished.deliveries[0]?.outcome, "ok", "the prod run's recorded outcome");
      checkEqual(finished.deliveries[0]?.outcome_message, "ran in prod", "the prod run's recorded message");
      // The other way round too, so the prod runner receiving the first job is the label's doing, not the order of connects.
      const testJob = await user.createRunnerJob({ name: "test only", handlerKey: LABELLED_HANDLER_KEY, requiredLabels: [TEST_LABEL] });
      const testRun = await user.triggerRun(testJob);
      await test.expect("handler_invoked", (event) => event.run_id === testRun.id);
      await user.waitForRun(testJob, testRun.id, ["succeeded"], RUN_TIMEOUT_MS);
      check(!test.events.some((event) => event.type === "handler_invoked" && event.run_id === prodRun.id), "the test runner ran the prod job");
      check(!prod.events.some((event) => event.type === "handler_invoked" && event.run_id === testRun.id), "the prod runner ran the test job");
    },
  },
  {
    name: "rejects an announcement carrying a label the worker key does not allow as a typed announcement_rejected",
    async run(context) {
      const user = context.newUser();
      const rejected = await context.launch({
        token: await user.createWorkerKey("test-key", [TEST_LABEL]),
        labels: [PROD_LABEL],
        handlers: [handler("widened", "reply_ok", "x")],
      });
      checkEqual((await rejected.expect("connect_failed")).reason, "announcement_rejected", "a label outside the key's allowed set");
      await rejected.expectNone("connected", 500);
    },
  },
  {
    name: "connects without announcing labels on a key that allows labels and receives an unlabelled job",
    async run(context) {
      const user = context.newUser();
      const adapter = await context.connect({
        token: await user.createWorkerKey("labels-allowed", [PROD_LABEL]),
        handlers: [handler("unlabelled-handler", "reply_ok", "no labels needed")],
      });
      const jobId = await user.createRunnerJob({ name: "unlabelled", handlerKey: "unlabelled-handler" });
      const run = await user.triggerRun(jobId);
      await adapter.expect("handler_invoked", (event) => event.run_id === run.id);
      const finished = await user.waitForRun(jobId, run.id, ["succeeded"], RUN_TIMEOUT_MS);
      checkEqual(finished.deliveries[0]?.outcome_message, "no labels needed", "the recorded message");
    },
  },
  {
    name: "creates a declared job as code-managed and runs it on a trigger",
    requires: "declarations",
    async run(context) {
      const user = context.newUser();
      const adapter = await context.connect({
        token: await user.createWorkerKey("declares"),
        handlers: [declared(handler(DECLARED_HANDLER_KEY, "reply_ok", DECLARED_MESSAGE), declaration(DECLARED_JOB_NAME, DECLARED_HANDLER_KEY, DECLARED_CRON))],
      });
      const job = await user.waitForJob(DECLARED_JOB_NAME, DECLARATION_WAIT_MS);
      checkEqual(job.managed_by, "code", "the declared job's manager");
      checkEqual(job.schedule.kind === "cron" ? job.schedule.expression : undefined, DECLARED_CRON, "the declared job's cron");
      checkEqual(job.time_zone, DECLARED_TIME_ZONE, "the declared job's time zone");
      const run = await user.triggerRun(job.id);
      await adapter.expect("handler_invoked", (event) => event.run_id === run.id);
      await adapter.expect("report_recorded");
      const finished = await user.waitForRun(job.id, run.id, ["succeeded"], RUN_TIMEOUT_MS);
      checkEqual(finished.deliveries[0]?.outcome, "ok", "the declared run's recorded outcome");
      checkEqual(finished.deliveries[0]?.outcome_message, DECLARED_MESSAGE, "the declared run's recorded message");
    },
  },
  {
    name: "creates a manual declaration without a schedule and runs it on a trigger",
    requires: "manual_declarations",
    async run(context) {
      const user = context.newUser();
      const adapter = await context.connect({
        token: await user.createWorkerKey("declares-manual"),
        handlers: [
          declared(handler(MANUAL_DECLARED_HANDLER_KEY, "reply_ok", MANUAL_DECLARED_MESSAGE), {
            name: MANUAL_DECLARED_JOB_NAME,
            handler_key: MANUAL_DECLARED_HANDLER_KEY,
            manual: true,
          }),
        ],
      });
      const job = await user.waitForJob(MANUAL_DECLARED_JOB_NAME, DECLARATION_WAIT_MS);
      checkEqual(job.managed_by, "code", "the manual declared job's manager");
      checkEqual(job.schedule.kind, "manual", "the manual declared job's schedule kind");
      const run = await user.triggerRun(job.id);
      await adapter.expect("handler_invoked", (event) => event.run_id === run.id);
      await adapter.expect("report_recorded");
      const finished = await user.waitForRun(job.id, run.id, ["succeeded"], RUN_TIMEOUT_MS);
      checkEqual(finished.deliveries[0]?.outcome, "ok", "the manual declared run's recorded outcome");
      checkEqual(finished.deliveries[0]?.outcome_message, MANUAL_DECLARED_MESSAGE, "the manual declared run's recorded message");
    },
  },
  {
    name: "a refused declaration leaves the runner's other handlers and declarations working",
    requires: "declarations",
    async run(context) {
      const user = context.newUser();
      const adapter = await context.connect({
        token: await user.createWorkerKey("declares-one-bad"),
        handlers: [
          declared(handler(REFUSED_HANDLER_KEY, "reply_ok", HAND_MESSAGE), declaration(REFUSED_JOB_NAME, REFUSED_HANDLER_KEY, REFUSED_CRON)),
          declared(handler(SERVED_HANDLER_KEY, "reply_ok", SERVED_MESSAGE), declaration(SERVED_JOB_NAME, SERVED_HANDLER_KEY, DECLARED_CRON)),
        ],
      });
      const served = await user.waitForJob(SERVED_JOB_NAME, DECLARATION_WAIT_MS);
      checkEqual(served.managed_by, "code", "the valid declaration's manager");
      const servedRun = await user.triggerRun(served.id);
      await adapter.expect("handler_invoked", (event) => event.run_id === servedRun.id);
      const servedDone = await user.waitForRun(served.id, servedRun.id, ["succeeded"], RUN_TIMEOUT_MS);
      checkEqual(servedDone.deliveries[0]?.outcome_message, SERVED_MESSAGE, "the valid declaration's recorded message");
      checkEqual((await user.findJobsByName(REFUSED_JOB_NAME)).length, 0, "jobs created from the refused declaration");
      // The refused declaration's handler is still announced and served: a job made by hand for its key runs.
      const handJob = await user.createRunnerJob({ name: HAND_JOB_NAME, handlerKey: REFUSED_HANDLER_KEY });
      const handRun = await user.triggerRun(handJob);
      await adapter.expect("handler_invoked", (event) => event.run_id === handRun.id);
      const handDone = await user.waitForRun(handJob, handRun.id, ["succeeded"], RUN_TIMEOUT_MS);
      checkEqual(handDone.deliveries[0]?.outcome_message, HAND_MESSAGE, "the refused declaration's handler's recorded message");
    },
  },
  {
    name: "an announced outcome or refusal reason the SDK does not know neither fails nor drops the connection",
    requires: "declarations",
    async run(context) {
      const user = context.newUser();
      // Tron answers both declarations; the proxy turns its answers into values only a newer Tron would send.
      const proxy = await context.proxy({
        rewriteAnnounced: (frame) => ({
          ...frame,
          jobs: frame.jobs?.map((result) =>
            result.name === FUTURE_JOB_NAME
              ? { ...result, outcome: { ...result.outcome, status: FUTURE_STATUS } }
              : { ...result, outcome: { status: "refused", reason: FUTURE_REASON } },
          ),
        }),
      });
      const adapter = await context.connect({
        token: await user.createWorkerKey("future-outcomes"),
        tronUrl: proxy.url,
        handlers: [
          declared(handler(FUTURE_HANDLER_KEY, "reply_ok", FUTURE_MESSAGE), declaration(FUTURE_JOB_NAME, FUTURE_HANDLER_KEY, DECLARED_CRON)),
          declared(handler(FUTURE_REFUSED_HANDLER_KEY, "reply_ok", HAND_MESSAGE), declaration(FUTURE_REFUSED_JOB_NAME, FUTURE_REFUSED_HANDLER_KEY, DECLARED_CRON)),
        ],
      });
      const job = await user.waitForJob(FUTURE_JOB_NAME, DECLARATION_WAIT_MS);
      const run = await user.triggerRun(job.id);
      await adapter.expect("handler_invoked", (event) => event.run_id === run.id);
      const done = await user.waitForRun(job.id, run.id, ["succeeded"], RUN_TIMEOUT_MS);
      checkEqual(done.deliveries[0]?.outcome_message, FUTURE_MESSAGE, "the recorded message of a job answered with an unknown outcome");
      checkEqual(proxy.connections, 1, "connections the runner opened (an undecodable announced frame makes it reconnect)");
    },
  },
  {
    name: "a runner declaring jobs connects to a Tron without declaration support and still serves its handlers",
    requires: "declarations",
    serverLacks: "declarations",
    async run(context) {
      const user = context.newUser();
      const adapter = await context.connect({
        token: await user.createWorkerKey("declares-on-old-tron"),
        handlers: [declared(handler(FALLBACK_HANDLER_KEY, "reply_ok", FALLBACK_MESSAGE), declaration(FALLBACK_JOB_NAME, FALLBACK_HANDLER_KEY, DECLARED_CRON))],
      });
      const job = await user.createRunnerJob({ name: HAND_JOB_NAME, handlerKey: FALLBACK_HANDLER_KEY });
      const run = await user.triggerRun(job);
      await adapter.expect("handler_invoked", (event) => event.run_id === run.id);
      const done = await user.waitForRun(job, run.id, ["succeeded"], RUN_TIMEOUT_MS);
      checkEqual(done.deliveries[0]?.outcome_message, FALLBACK_MESSAGE, "the declaring runner's recorded message");
      checkEqual((await user.findJobsByName(FALLBACK_JOB_NAME)).length, 0, "jobs created from a declaration Tron cannot read");
    },
  },
];
