// Jobs declared beside their handlers: what is announced, how Tron's per-job answers are surfaced, and the fallback for a
// Tron that does not take declarations. Runs against a scripted in-process server; the conformance suite covers a real Tron.
import assert from "node:assert/strict";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { after, before, describe, test } from "node:test";
import { type AddressInfo } from "node:net";
import { WebSocketServer, type WebSocket as ServerSocket } from "ws";
// declaration-example:start
import { FileSecretStore, ok, Runner, type JobDeclaration } from "../src/index.ts";
// declaration-example:end
import {
  DECLARATIONS_NOT_SUPPORTED,
  MAX_JOB_DECLARATIONS,
  RunnerStateError,
  type JobDeclarationResult,
  type RunnerLogger,
} from "../src/index.ts";
import { toWireDeclaration } from "../src/declaration.ts";
import { Convert, type AnnounceFrame, type ReportFrame, type RunnerFrameKind } from "../src/generated/protocol.ts";

const SESSION_ID = "5b6c1c0e-2f0a-4c8e-9d54-0a7a1d6a2b00";
const JOB_ID = "5b6c1c0e-2f0a-4c8e-9d54-0a7a1d6a2b03";
const SECRET = "delivery-secret";

const frameDecoders = {
  authenticate: Convert.toAuthenticateFrame,
  announce: Convert.toAnnounceFrame,
  accept: Convert.toAcceptFrame,
  report: Convert.toReportFrame,
  checkpoint: Convert.toCheckpointFrame,
} satisfies Record<RunnerFrameKind, (json: string) => unknown>;

/**
 * A Tron stand-in. `declarations: "answers"` answers each declared job with `answer`; `"unsupported"` behaves like a
 * Tron that predates declarations: an announcement carrying `jobs` is a malformed message, one without is announced.
 */
class FakeTron {
  readonly server: WebSocketServer;
  readonly sockets: ServerSocket[] = [];
  readonly announcements: AnnounceFrame[] = [];
  readonly announcementTexts: string[] = [];
  readonly reports: ReportFrame[] = [];
  declarations: "answers" | "unsupported" = "answers";
  answer: (name: string) => JobDeclarationResult["outcome"] = () => ({ status: "applied", job_id: JOB_ID });

  private constructor(server: WebSocketServer) {
    this.server = server;
    server.on("connection", (socket) => {
      this.sockets.push(socket);
      socket.on("message", (data) => this.onFrame(socket, data.toString()));
    });
  }

  static async start(): Promise<FakeTron> {
    const server = new WebSocketServer({ port: 0, host: "127.0.0.1" });
    await new Promise((resolve) => server.once("listening", resolve));
    return new FakeTron(server);
  }

  get url(): string {
    return `http://127.0.0.1:${(this.server.address() as AddressInfo).port}`;
  }

  /** The socket of the most recent connection that was announced. */
  async announced(count: number): Promise<ServerSocket> {
    while (this.sockets.length < count) await new Promise((resolve) => setTimeout(resolve, 10));
    return this.sockets[count - 1] as ServerSocket;
  }

  push(socket: ServerSocket, handlerKey: string, deliveryId: string): void {
    socket.send(
      Convert.workFrameToJson({
        type: "work",
        delivery_id: deliveryId,
        run_id: "5b6c1c0e-2f0a-4c8e-9d54-0a7a1d6a2b02",
        job_id: JOB_ID,
        job_name: "nightly-report",
        handler_key: handlerKey,
        scheduled_for: "2026-01-02T03:04:05Z",
        accept_deadline: "2026-01-02T03:04:35Z",
      }),
    );
  }

  async reported(count: number): Promise<void> {
    while (this.reports.length < count) await new Promise((resolve) => setTimeout(resolve, 10));
  }

  private onFrame(socket: ServerSocket, text: string): void {
    const frame = frameDecoders[Convert.toRunnerFrameTag(text).type](text);
    switch (frame.type) {
      case "authenticate":
        socket.send(Convert.authenticatedFrameToJson({ type: "authenticated", session_id: SESSION_ID, worker_api_key_id: SESSION_ID }));
        break;
      case "announce": {
        this.announcements.push(frame);
        this.announcementTexts.push(text);
        const jobs = frame.announcement.jobs;
        if (this.declarations === "unsupported") {
          socket.send(
            jobs === undefined
              ? Convert.announcedFrameToJson({ type: "announced" })
              : Convert.protocolErrorFrameToJson({ type: "protocol_error", reason: "malformed_message" }),
          );
        } else {
          socket.send(
            Convert.announcedFrameToJson({
              type: "announced",
              ...(jobs === undefined ? {} : { jobs: jobs.map((job) => ({ name: job.name, outcome: this.answer(job.name) })) }),
            }),
          );
        }
        break;
      }
      case "accept":
        socket.send(Convert.acceptedFrameToJson({ type: "accepted", delivery_id: frame.delivery_id, secret: SECRET }));
        break;
      case "report":
        this.reports.push(frame);
        socket.send(Convert.reportRecordedFrameToJson({ type: "report_recorded", delivery_id: frame.delivery_id, late: false }));
        break;
    }
  }

  async close(): Promise<void> {
    for (const socket of this.sockets) socket.terminate();
    await new Promise((resolve) => this.server.close(resolve));
  }
}

/** A logger that keeps every line by level. */
class Recorded implements RunnerLogger {
  readonly lines: { level: "debug" | "info" | "warn"; message: string }[] = [];
  debug(message: string): void {
    this.lines.push({ level: "debug", message });
  }
  info(message: string): void {
    this.lines.push({ level: "info", message });
  }
  warn(message: string): void {
    this.lines.push({ level: "warn", message });
  }
  at(level: "debug" | "info" | "warn"): string[] {
    return this.lines.filter((line) => line.level === level).map((line) => line.message);
  }
}

function scratch(): string {
  return mkdtempSync(join(tmpdir(), "tron-runner-declarations-"));
}

describe("JobDeclaration on the wire", () => {
  test("a declaration with only name and cron leaves every setting to Tron", () => {
    assert.deepEqual(toWireDeclaration("send-report", { name: "nightly", cron: "0 30 5 * * *" }), {
      name: "nightly",
      handler_key: "send-report",
      cron: "0 30 5 * * *",
    });
  });

  test("every setting is sent under the protocol field names", () => {
    const job: JobDeclaration = {
      name: "nightly",
      cron: "0 30 5 * * *",
      timeZone: "Europe/Stockholm",
      overlapPolicy: "queue_one",
      retries: { maxAttempts: 3, backoff: "exponential", backoffSeconds: 5, maxBackoffSeconds: 60, onErr: true, onDisconnect: true },
      missedRun: { policy: "deferred_until_runner", limit: 2 },
      deliveryMode: { mode: "every_connected", minimumSuccessCount: 1 },
      deliveryTimeoutSeconds: 45,
      latenessThresholdSeconds: 120,
      missGraceSeconds: 30,
      notifications: { events: ["failed", "recovered"], reminderIntervalSeconds: 3600 },
    };
    assert.deepEqual(toWireDeclaration("send-report", job), {
      name: "nightly",
      handler_key: "send-report",
      cron: "0 30 5 * * *",
      time_zone: "Europe/Stockholm",
      overlap_policy: "queue_one",
      retry_policy: {
        max_attempts: 3,
        backoff: "exponential",
        backoff_seconds: 5,
        max_backoff_seconds: 60,
        on_err: true,
        on_accept_timeout: false,
        on_disconnect: true,
        on_interrupted: false,
        on_network_error: false,
        on_retryable_status: false,
        on_timeout: false,
        record_response_excerpt: false,
        response_excerpt_max_bytes: 512,
      },
      missed_run: { policy: "deferred_until_runner", limit: 2 },
      delivery_mode: { mode: "every_connected", minimum_success_count: 1 },
      delivery_timeout_seconds: 45,
      lateness_threshold_seconds: 120,
      miss_grace_seconds: 30,
      notifications: { events: ["failed", "recovered"], reminder_interval_seconds: 3600 },
    });
  });

  test("each missed-run policy and delivery mode has its wire shape", () => {
    const wire = (job: Partial<JobDeclaration>) => toWireDeclaration("k", { name: "n", cron: "0 * * * * *", ...job });
    assert.deepEqual(wire({ missedRun: { policy: "skip" } }).missed_run, { policy: "skip" });
    assert.deepEqual(wire({ deliveryMode: { mode: "one_runner" } }).delivery_mode, { mode: "one_runner" });
    assert.deepEqual(wire({ deliveryMode: { mode: "every_connected" } }).delivery_mode, { mode: "every_connected" });
    assert.deepEqual(wire({ deliveryMode: { mode: "advanced_at_most", count: 2 } }).delivery_mode, { mode: "advanced_at_most", count: 2 });
    assert.deepEqual(wire({ deliveryMode: { mode: "advanced_at_least", count: 3 } }).delivery_mode, { mode: "advanced_at_least", count: 3 });
  });
});

describe("Runner with job declarations", () => {
  let tron: FakeTron;
  let directory: string;
  // Every runner a test made, stopped at the end even when its test failed, so a failure cannot hang the run.
  const made: Runner[] = [];
  before(async () => {
    tron = await FakeTron.start();
    directory = scratch();
  });
  after(async () => {
    await Promise.all(made.map((sdk) => sdk.stop()));
    await tron.close();
    rmSync(directory, { recursive: true, force: true });
  });

  function runner(logger: RunnerLogger, name: string): Runner {
    const sdk = new Runner({
      url: tron.url,
      token: "worker-token",
      secretStore: new FileSecretStore(join(directory, name)),
      logger,
      backoff: { initialMs: 10, maxMs: 10 },
    });
    made.push(sdk);
    return sdk;
  }

  test("a runner without declarations announces no jobs, exactly as before", async () => {
    tron.declarations = "answers";
    const before = tron.announcementTexts.length;
    const logger = new Recorded();
    const sdk = runner(logger, "plain").handle("plain", () => ok("ran"));
    await sdk.start();
    assert.equal(tron.announcements[before]?.announcement.jobs, undefined);
    assert.ok(!tron.announcementTexts[before]?.includes('"jobs"'), "the announce frame has no jobs field");
    assert.deepEqual(logger.lines, []);
    await sdk.stop();
  });

  test("declarations are announced beside their handlers; a handler without one is announced only as a key", async () => {
    tron.declarations = "answers";
    tron.answer = () => ({ status: "applied", job_id: JOB_ID });
    const before = tron.announcements.length;
    const sdk = runner(new Recorded(), "announced")
      .handle("send-report", () => ok("sent"), { name: "nightly-report", cron: "0 30 5 * * *", timeZone: "Europe/Stockholm" })
      .handle("ad-hoc", () => ok("ran"));
    await sdk.start();
    const announcement = tron.announcements[before]?.announcement;
    assert.deepEqual(announcement?.handler_keys, ["send-report", "ad-hoc"]);
    assert.deepEqual(
      announcement?.jobs?.map((job) => [job.name, job.handler_key, job.cron, job.time_zone, job.overlap_policy, job.retry_policy]),
      [["nightly-report", "send-report", "0 30 5 * * *", "Europe/Stockholm", undefined, undefined]],
    );
    assert.ok(!tron.announcementTexts[before]?.includes("overlap_policy"), "a setting left out is not sent");
    await sdk.stop();
  });

  test("each answer is logged and emitted; a refused declaration never stops the runner or its other handlers", async () => {
    tron.declarations = "answers";
    tron.answer = (name) =>
      name === "broken"
        ? { status: "refused", reason: "invalid_cron" }
        : name === "steady"
          ? { status: "unchanged", job_id: JOB_ID }
          : {
              status: "conflict",
              job_id: JOB_ID,
              conflict: { pinned: { declaration_hash: "abc123", sdk_version: "0.2.0", runner_version: "1.0.0" }, others: [] },
            };
    const logger = new Recorded();
    const results: JobDeclarationResult[] = [];
    const socketsBefore = tron.sockets.length;
    const reportsBefore = tron.reports.length;
    const sdk = runner(logger, "refused")
      .handle("broken-handler", () => ok("broken handler ran"), { name: "broken", cron: "not a cron" })
      .handle("steady-handler", () => ok("steady handler ran"), { name: "steady", cron: "0 * * * * *" })
      .handle("rolling-handler", () => ok("rolling handler ran"), { name: "rolling", cron: "0 * * * * *" })
      .on("jobDeclared", (result) => results.push(result));
    await sdk.start();

    assert.deepEqual(
      results.map((result) => [result.name, result.outcome.status, result.outcome.reason]),
      [
        ["broken", "refused", "invalid_cron"],
        ["steady", "unchanged", undefined],
        ["rolling", "conflict", undefined],
      ],
    );
    assert.deepEqual(logger.at("warn"), [
      `[tron-runner] declared job "broken" refused: invalid_cron`,
      `[tron-runner] declared job "rolling" conflicts with another live declaration; job ${JOB_ID} keeps following abc123 (sdk 0.2.0, runner 1.0.0)`,
    ]);
    assert.deepEqual(logger.at("debug"), [`[tron-runner] declared job "steady" unchanged (job ${JOB_ID})`]);

    // Every handler, the refused declaration's included, is still served.
    const socket = await tron.announced(socketsBefore + 1);
    tron.push(socket, "broken-handler", "5b6c1c0e-2f0a-4c8e-9d54-0a7a1d6a2c01");
    tron.push(socket, "steady-handler", "5b6c1c0e-2f0a-4c8e-9d54-0a7a1d6a2c02");
    await tron.reported(reportsBefore + 2);
    assert.deepEqual(
      tron.reports.slice(reportsBefore).map((report) => report.outcome.ok).sort(),
      ["broken handler ran", "steady handler ran"],
    );
    await sdk.stop();
  });

  test("an outcome or refusal reason this SDK does not know is emitted as sent; the runner still connects and serves", async () => {
    tron.declarations = "answers";
    tron.answer = (name) =>
      name === "nightly" ? { status: "superseded_by_a_newer_tron", job_id: JOB_ID } : { status: "refused", reason: "refused_by_a_newer_tron" };
    const logger = new Recorded();
    const results: JobDeclarationResult[] = [];
    const socketsBefore = tron.sockets.length;
    const reportsBefore = tron.reports.length;
    const sdk = runner(logger, "unknown-outcome")
      .handle("send-report", () => ok("sent"), { name: "nightly", cron: "0 30 5 * * *" })
      .handle("cleanup", () => ok("cleaned"), { name: "hourly", cron: "0 0 * * * *" })
      .on("jobDeclared", (result) => results.push(result));
    await sdk.start();

    assert.deepEqual(
      results.map((result) => [result.name, result.outcome.status, result.outcome.reason]),
      [
        ["nightly", "superseded_by_a_newer_tron", undefined],
        ["hourly", "refused", "refused_by_a_newer_tron"],
      ],
    );
    assert.deepEqual(logger.at("warn"), [
      `[tron-runner] declared job "nightly" answered with an outcome this SDK does not know: superseded_by_a_newer_tron (job ${JOB_ID})`,
      `[tron-runner] declared job "hourly" refused: refused_by_a_newer_tron`,
    ]);
    const socket = await tron.announced(socketsBefore + 1);
    tron.push(socket, "send-report", "5b6c1c0e-2f0a-4c8e-9d54-0a7a1d6a2c11");
    await tron.reported(reportsBefore + 1);
    assert.deepEqual(tron.reports.slice(reportsBefore).map((report) => report.outcome.ok), ["sent"]);
    assert.equal(tron.sockets.length, socketsBefore + 1, "one connection, never dropped and retried");
    await sdk.stop();
  });

  test("declarations are announced again on every reconnect, and answered each time", async () => {
    tron.declarations = "answers";
    tron.answer = () => ({ status: "applied", job_id: JOB_ID });
    const socketsBefore = tron.sockets.length;
    const announcementsBefore = tron.announcements.length;
    const logger = new Recorded();
    let answers = 0;
    const sdk = runner(logger, "reconnect")
      .handle("send-report", () => ok("sent"), { name: "nightly-report", cron: "0 30 5 * * *" })
      .on("jobDeclared", () => answers++);
    const reconnected = new Promise<void>((resolve) => {
      let sessions = 0;
      sdk.on("connected", () => ++sessions === 2 && resolve());
    });
    await sdk.start();
    (await tron.announced(socketsBefore + 1)).terminate();
    await reconnected;
    const sent = tron.announcements.slice(announcementsBefore).map((frame) => frame.announcement.jobs?.map((job) => job.name));
    assert.deepEqual(sent, [["nightly-report"], ["nightly-report"]]);
    assert.equal(answers, 2);
    assert.deepEqual(logger.at("info"), [
      `[tron-runner] declared job "nightly-report" applied (job ${JOB_ID})`,
      `[tron-runner] declared job "nightly-report" applied (job ${JOB_ID})`,
    ]);
    await sdk.stop();
  });

  test("against a Tron without declaration support the runner announces without jobs, says so once and serves its handlers", async () => {
    tron.declarations = "unsupported";
    const socketsBefore = tron.sockets.length;
    const announcementsBefore = tron.announcements.length;
    const reportsBefore = tron.reports.length;
    const logger = new Recorded();
    let answers = 0;
    const sdk = runner(logger, "unsupported")
      .handle("send-report", () => ok("served without declarations"), { name: "nightly-report", cron: "0 30 5 * * *" })
      .on("jobDeclared", () => answers++);
    const reconnected = new Promise<void>((resolve) => {
      let sessions = 0;
      sdk.on("connected", () => ++sessions === 2 && resolve());
    });
    await sdk.start();

    const socket = await tron.announced(socketsBefore + 1);
    tron.push(socket, "send-report", "5b6c1c0e-2f0a-4c8e-9d54-0a7a1d6a2c03");
    await tron.reported(reportsBefore + 1);
    assert.equal(tron.reports[reportsBefore]?.outcome.ok, "served without declarations");

    socket.terminate();
    await reconnected;
    const sent = tron.announcements.slice(announcementsBefore).map((frame) => frame.announcement.jobs?.length);
    // Each connection: first with the job, then again without it on the same connection.
    assert.deepEqual(sent, [1, undefined, 1, undefined]);
    assert.deepEqual(logger.at("warn"), [`[tron-runner] ${DECLARATIONS_NOT_SUPPORTED}`]);
    assert.equal(answers, 0);
    await sdk.stop();
  });

  test("without a logger only refusals and conflicts are written, as warnings, and nothing goes to stdout", async () => {
    tron.declarations = "answers";
    tron.answer = (name) => (name === "broken" ? { status: "refused", reason: "unknown_time_zone" } : { status: "applied", job_id: JOB_ID });
    const written: string[] = [];
    const original = { info: console.info, debug: console.debug, log: console.log, warn: console.warn };
    console.info = console.debug = console.log = (...args: unknown[]) => void written.push(`stdout ${args.join(" ")}`);
    console.warn = (...args: unknown[]) => void written.push(`warn ${args.join(" ")}`);
    try {
      const sdk = new Runner({ url: tron.url, token: "worker-token", secretStore: new FileSecretStore(join(directory, "default-logger")) })
        .handle("good-handler", () => ok("ran"), { name: "good", cron: "0 * * * * *" })
        .handle("broken-handler", () => ok("ran"), { name: "broken", cron: "0 * * * * *", timeZone: "Mars/Olympus" });
      made.push(sdk);
      await sdk.start();
    } finally {
      Object.assign(console, original);
    }
    assert.deepEqual(written, [`warn [tron-runner] declared job "broken" refused: unknown_time_zone`]);
  });

  test(`a runner declares at most ${MAX_JOB_DECLARATIONS} jobs`, () => {
    const sdk = runner(new Recorded(), "limit");
    for (let index = 0; index < MAX_JOB_DECLARATIONS; index++) {
      sdk.handle(`handler-${index}`, () => ok("ran"), { name: `job-${index}`, cron: "0 * * * * *" });
    }
    assert.throws(
      () => sdk.handle("one-too-many", () => ok("ran"), { name: "one-too-many", cron: "0 * * * * *" }),
      (error: unknown) => error instanceof RunnerStateError,
    );
    // A handler without a declaration is still accepted.
    sdk.handle("undeclared", () => ok("ran"));
  });

  test("the README's declaration example runs as written", async () => {
    tron.declarations = "answers";
    tron.answer = () => ({ status: "applied", job_id: JOB_ID });
    const before = tron.announcements.length;
    const socketsBefore = tron.sockets.length;
    const reportsBefore = tron.reports.length;
    process.env.TRON_URL = tron.url;
    process.env.TRON_WORKER_KEY = "worker-token";
    process.env.TRON_SECRET_DIR = join(directory, "documented");

    // declaration-example:start
    const runner = new Runner({
      url: process.env.TRON_URL!,
      token: process.env.TRON_WORKER_KEY!,
      secretStore: new FileSecretStore(process.env.TRON_SECRET_DIR!),
    });

    const nightly: JobDeclaration = {
      name: "nightly-report",
      cron: "0 30 5 * * *", // cron with a seconds field
      timeZone: "Europe/Stockholm",
      overlapPolicy: "skip",
      retries: { maxAttempts: 3, backoff: "exponential", backoffSeconds: 30, maxBackoffSeconds: 600, onErr: true },
      missedRun: { policy: "deferred_until_runner", limit: 1 },
      deliveryMode: { mode: "one_runner" },
      deliveryTimeoutSeconds: 30,
      latenessThresholdSeconds: 600,
      notifications: { events: ["failed", "missed"] },
    };

    runner.handle("send-report", (delivery) => ok(`sent the report for ${delivery.jobName}`), nightly);
    runner.handle("ad-hoc", () => ok("ran")); // a handler without a declaration, exactly as before

    // A refusal or conflict is logged as a warning; every answer, with its typed reason, also arrives here.
    runner.on("jobDeclared", (result) => {
      if (result.outcome.status === "refused") console.warn(`${result.name} was refused: ${result.outcome.reason}`);
    });

    await runner.start();
    // declaration-example:end
    made.push(runner);

    const announcement = tron.announcements[before]?.announcement;
    assert.deepEqual(announcement?.jobs?.map((job) => [job.name, job.handler_key, job.time_zone]), [["nightly-report", "send-report", "Europe/Stockholm"]]);
    const socket = await tron.announced(socketsBefore + 1);
    tron.push(socket, "send-report", "5b6c1c0e-2f0a-4c8e-9d54-0a7a1d6a2c04");
    await tron.reported(reportsBefore + 1);
    assert.equal(tron.reports[reportsBefore]?.outcome.ok, "sent the report for nightly-report");
    await runner.stop();

    delete process.env.TRON_URL;
    delete process.env.TRON_WORKER_KEY;
    delete process.env.TRON_SECRET_DIR;
  });

  test("the README shows the declaration example exactly as tested", () => {
    const here = dirname(fileURLToPath(import.meta.url));
    const source = readFileSync(join(here, "declarations.test.ts"), "utf8").split("\n");
    const regions: string[][] = [];
    let current: string[] | undefined;
    for (const line of source) {
      if (line.trim() === "// declaration-example:start") current = [];
      else if (line.trim() === "// declaration-example:end" && current) {
        regions.push(current);
        current = undefined;
      } else if (current) current.push(line);
    }
    const dedent = (lines: string[]) => {
      const indent = Math.min(...lines.filter((line) => line.trim() !== "").map((line) => line.length - line.trimStart().length));
      return lines.map((line) => line.slice(indent)).join("\n");
    };
    const expected = `${regions.map(dedent).join("\n\n").replace("../src/index.ts", "@cruma-io/tron-runner")}\n`;
    const readme = readFileSync(join(here, "..", "README.md"), "utf8");
    const documented = /<!-- declaration-example:start -->\n```ts\n([\s\S]*?)```\n<!-- declaration-example:end -->/.exec(readme)?.[1];
    assert.equal(documented, expected);
  });
});
