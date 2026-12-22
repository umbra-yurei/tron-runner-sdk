// Protocol behaviour of the SDK against a scripted in-process server. The shared conformance suite
// (conformance/) is the check against a real Tron; these run without one, so CI can run them.
import assert from "node:assert/strict";
import { mkdtempSync, rmSync, statSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { after, before, describe, test } from "node:test";
import { type AddressInfo } from "node:net";
import { WebSocketServer, type WebSocket as ServerSocket } from "ws";
import {
  AnnouncementRejectedError,
  AuthenticationFailedError,
  FileSecretStore,
  ok,
  PROTOCOL_VERSION,
  InvalidFrameError,
  ReportRejectedError,
  Runner,
  SDK_VERSION,
  UnreachableError,
  UnknownHandlerError,
} from "../src/index.ts";
import {
  Convert,
  type AcceptFrame,
  type AnnounceFrame,
  type ReportFrame,
  type RunnerFrameKind,
  type WorkFrame,
} from "../src/generated/protocol.ts";
import { RUNNER_CHANNEL_ADDRESS } from "../src/generated/protocol-version.ts";

const DELIVERY_ID = "5b6c1c0e-2f0a-4c8e-9d54-0a7a1d6a2b01";
const OTHER_DELIVERY_ID = "5b6c1c0e-2f0a-4c8e-9d54-0a7a1d6a2b04";
const SECRET = "delivery-secret";

const frameDecoders = {
  authenticate: Convert.toAuthenticateFrame,
  announce: Convert.toAnnounceFrame,
  accept: Convert.toAcceptFrame,
  report: Convert.toReportFrame,
  checkpoint: Convert.toCheckpointFrame,
} satisfies Record<RunnerFrameKind, (json: string) => unknown>;

/** A Tron stand-in: speaks the generated frames, records what the runner sends. */
class FakeTron {
  readonly server: WebSocketServer;
  readonly sockets: ServerSocket[] = [];
  readonly announcements: AnnounceFrame[] = [];
  /** Each announce frame exactly as the runner sent it. */
  readonly announcementTexts: string[] = [];
  /** The socket each announcement arrived on; a socket refused before announcing is in `sockets` but not here. */
  private readonly announcedSockets: ServerSocket[] = [];
  readonly reports: ReportFrame[] = [];
  readonly accepts: AcceptFrame[] = [];
  readonly tokens: string[] = [];
  acceptToken = true;
  /** Labels the worker key allows; an announcement carrying any other label is refused, as Tron does. */
  allowedLabels: readonly string[] = [];
  reportAnswer: "recorded" | "wrong_secret" = "recorded";

  private constructor(server: WebSocketServer) {
    this.server = server;
    server.on("connection", (socket, request) => {
      assert.equal(request.url, RUNNER_CHANNEL_ADDRESS);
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

  push(socket: ServerSocket, handlerKey = "backup", deliveryId = DELIVERY_ID, runState: Pick<WorkFrame, "attempt" | "state"> = {}): void {
    socket.send(
      Convert.workFrameToJson({
        type: "work",
        delivery_id: deliveryId,
        run_id: "5b6c1c0e-2f0a-4c8e-9d54-0a7a1d6a2b02",
        job_id: "5b6c1c0e-2f0a-4c8e-9d54-0a7a1d6a2b03",
        job_name: "nightly",
        handler_key: handlerKey,
        scheduled_for: "2026-01-02T03:04:05Z",
        accept_deadline: "2026-01-02T03:04:35Z",
        ...runState,
      }),
    );
  }

  async connected(count = 1): Promise<ServerSocket> {
    while (this.announcements.length < count) await new Promise((resolve) => setTimeout(resolve, 10));
    return this.announcedSockets[count - 1] as ServerSocket;
  }

  private onFrame(socket: ServerSocket, text: string): void {
    const frame = frameDecoders[Convert.toRunnerFrameTag(text).type](text);
    switch (frame.type) {
      case "authenticate":
        this.tokens.push(frame.token);
        if (this.acceptToken) {
          socket.send(Convert.authenticatedFrameToJson({ type: "authenticated", session_id: DELIVERY_ID, worker_api_key_id: DELIVERY_ID }));
        } else {
          socket.send(Convert.authenticationFailedFrameToJson({ type: "authentication_failed" }));
          socket.close();
        }
        break;
      case "announce":
        this.announcements.push(frame);
        this.announcementTexts.push(text);
        this.announcedSockets.push(socket);
        if ((frame.announcement.labels ?? []).every((label) => this.allowedLabels.includes(label))) {
          socket.send(Convert.announcedFrameToJson({ type: "announced" }));
        } else {
          socket.send(Convert.protocolErrorFrameToJson({ type: "protocol_error", reason: "invalid_announcement" }));
          socket.close();
        }
        break;
      case "accept":
        this.accepts.push(frame);
        socket.send(Convert.acceptedFrameToJson({ type: "accepted", delivery_id: frame.delivery_id, secret: SECRET }));
        break;
      case "report":
        this.reports.push(frame);
        socket.send(
          this.reportAnswer === "recorded"
            ? Convert.reportRecordedFrameToJson({ type: "report_recorded", delivery_id: frame.delivery_id, late: false })
            : Convert.reportRejectedFrameToJson({ type: "report_rejected", delivery_id: frame.delivery_id, reason: "wrong_secret" }),
        );
        break;
    }
  }

  async close(): Promise<void> {
    for (const socket of this.sockets) socket.terminate();
    await new Promise((resolve) => this.server.close(resolve));
  }
}

function scratch(): string {
  return mkdtempSync(join(tmpdir(), "tron-runner-test-"));
}

describe("FileSecretStore", () => {
  test("keeps one owner-only file per delivery until removed", async () => {
    const directory = scratch();
    try {
      const store = new FileSecretStore(join(directory, "secrets"));
      assert.deepEqual(await store.pending(), []);
      await store.save("delivery-1", "s1");
      await store.save("delivery-2", "s2");
      assert.equal(await store.load("delivery-1"), "s1");
      assert.deepEqual((await store.pending()).sort(), ["delivery-1", "delivery-2"]);
      assert.equal(statSync(join(directory, "secrets", "delivery-1.secret")).mode & 0o777, 0o600);
      await store.remove("delivery-1");
      assert.equal(await store.load("delivery-1"), undefined);
      assert.deepEqual(await store.pending(), ["delivery-2"]);
    } finally {
      rmSync(directory, { recursive: true, force: true });
    }
  });

  test("refuses an id that would leave the directory", async () => {
    const directory = scratch();
    try {
      await assert.rejects(new FileSecretStore(directory).save("../escape", "x"));
    } finally {
      rmSync(directory, { recursive: true, force: true });
    }
  });
});

describe("Runner", () => {
  let tron: FakeTron;
  let directory: string;
  before(async () => {
    tron = await FakeTron.start();
    directory = scratch();
  });
  after(async () => {
    await tron.close();
    rmSync(directory, { recursive: true, force: true });
  });

  function runner(secretDirectory = join(directory, "secrets")): Runner {
    return new Runner({ url: tron.url, token: "worker-token", secretStore: new FileSecretStore(secretDirectory), concurrencyCapacity: 3, displayName: "test runner" });
  }

  test("authenticates, announces its handlers, accepts work, reports Ok and drains on stop", async () => {
    const connectedBefore = tron.announcements.length;
    const sdk = runner().handle("backup", (delivery) => ok(`ran ${delivery.jobName}`));
    await sdk.start();
    const socket = await tron.connected(connectedBefore + 1);
    const announcement = tron.announcements[connectedBefore]?.announcement;
    assert.deepEqual(announcement?.handler_keys, ["backup"]);
    assert.equal(announcement?.concurrency_capacity, 3);
    assert.equal(announcement?.display_name, "test runner");
    assert.equal(announcement?.protocol_version, PROTOCOL_VERSION);
    assert.equal(announcement?.sdk_version, SDK_VERSION);
    assert.equal(tron.tokens.at(-1), "worker-token");

    const recorded = new Promise((resolve) => sdk.on("reportRecorded", resolve));
    tron.push(socket);
    assert.deepEqual(await recorded, { deliveryId: DELIVERY_ID, late: false });
    assert.equal(tron.reports.at(-1)?.outcome.ok, "ran nightly");
    assert.equal(tron.reports.at(-1)?.outcome.err, undefined);
    assert.equal(tron.reports.at(-1)?.secret, SECRET);
    assert.deepEqual(await sdk.pendingDeliveries(), [], "a recorded report deletes the stored secret");
    await sdk.stop();
  });

  test("reports a handler that throws as Err and surfaces a rejected report as a typed error", async () => {
    tron.reportAnswer = "wrong_secret";
    const sdk = runner(join(directory, "rejected")).handle("backup", () => {
      throw new Error("disk full");
    });
    const rejected = new Promise<unknown>((resolve) => sdk.on("error", resolve));
    const before = tron.announcements.length;
    await sdk.start();
    tron.push(await tron.connected(before + 1));
    const rejection = await rejected;
    await sdk.stop();
    tron.reportAnswer = "recorded";
    assert.equal(tron.reports.at(-1)?.outcome.err, "disk full");
    assert.ok(rejection instanceof ReportRejectedError);
    assert.equal(rejection.reason, "wrong_secret");
    assert.deepEqual(await new FileSecretStore(join(directory, "rejected")).pending(), [DELIVERY_ID], "a rejected report keeps the secret");
  });

  // What a Tron with run state may send an SDK without it.
  test("serves a retry's work frame carrying attempt and state, and surfaces an answer to a checkpoint it never sent", async () => {
    const sdk = runner(join(directory, "run-state")).handle("backup", () => ok("resumed"));
    const errors: unknown[] = [];
    sdk.on("error", (error) => errors.push(error));
    const recorded = new Promise((resolve) => sdk.on("reportRecorded", resolve));
    const before = tron.announcements.length;
    await sdk.start();
    const socket = await tron.connected(before + 1);
    socket.send(Convert.checkpointRecordedFrameToJson({ type: "checkpoint_recorded", delivery_id: DELIVERY_ID }));
    socket.send(Convert.checkpointRefusedFrameToJson({ type: "checkpoint_refused", delivery_id: DELIVERY_ID, reason: "superseded" }));
    tron.push(socket, "backup", DELIVERY_ID, { attempt: 2, state: "page 4 of 9" });
    await recorded;
    await sdk.stop();
    assert.equal(tron.reports.at(-1)?.outcome.ok, "resumed");
    assert.equal(tron.reports.at(-1)?.state, undefined);
    assert.equal(errors.length, 2);
    assert.ok(errors.every((error) => error instanceof InvalidFrameError));
    assert.equal(tron.announcements.length, before + 1, "the connection survived");
  });

  test("reconnects with a fresh authenticate and announce after the connection drops", async () => {
    const before = tron.announcements.length;
    const sdk = runner().handle("backup", () => ok("x"));
    const sessions: string[] = [];
    sdk.on("connected", (session) => sessions.push(session.sessionId));
    await sdk.start();
    (await tron.connected(before + 1)).terminate();
    await tron.connected(before + 2);
    while (sessions.length < 2) await new Promise((resolve) => setTimeout(resolve, 10));
    await sdk.stop();
  });

  test("routes each work frame to the handler registered for its key", async () => {
    const sdk = runner(join(directory, "routing"))
      .handle("a", () => ok("from a"))
      .handle("b", () => ok("from b"));
    const before = tron.announcements.length;
    const reports = tron.reports.length;
    const recorded: unknown[] = [];
    sdk.on("reportRecorded", (event) => recorded.push(event));
    await sdk.start();
    const socket = await tron.connected(before + 1);
    tron.push(socket, "b", DELIVERY_ID);
    tron.push(socket, "a", OTHER_DELIVERY_ID);
    while (recorded.length < 2) await new Promise((resolve) => setTimeout(resolve, 10));
    await sdk.stop();
    const outcomes = new Map(tron.reports.slice(reports).map((report) => [report.delivery_id, report.outcome.ok]));
    assert.equal(outcomes.get(DELIVERY_ID), "from b");
    assert.equal(outcomes.get(OTHER_DELIVERY_ID), "from a");
  });

  test("does not accept a delivery for an unregistered key and emits UnknownHandlerError", async () => {
    const sdk = runner(join(directory, "unknown")).handle("a", () => ok("a"));
    const errors: unknown[] = [];
    sdk.on("error", (error) => errors.push(error));
    const before = tron.announcements.length;
    const reports = tron.reports.length;
    const accepts = tron.accepts.length;
    await sdk.start();
    tron.push(await tron.connected(before + 1), "missing");
    while (errors.length === 0) await new Promise((resolve) => setTimeout(resolve, 10));
    await sdk.stop();
    const error = errors[0];
    assert.ok(error instanceof UnknownHandlerError);
    assert.equal(error.kind, "unknown_handler");
    assert.equal(error.handlerKey, "missing");
    assert.equal(error.deliveryId, DELIVERY_ID);
    assert.equal(tron.accepts.length, accepts);
    assert.equal(tron.reports.length, reports);
  });

  test("fails start with a typed error for a rejected token and for an unreachable Tron", async () => {
    tron.acceptToken = false;
    await assert.rejects(runner().handle("backup", () => ok("x")).start(), AuthenticationFailedError);
    tron.acceptToken = true;
    const unreachable = new Runner({ url: "http://127.0.0.1:1", token: "t", secretStore: new FileSecretStore(directory) }).handle("backup", () => ok("x"));
    await assert.rejects(unreachable.start(), UnreachableError);
  });

  test("announces no labels field at all when labels are not configured", async () => {
    const before = tron.announcements.length;
    const sdk = runner(join(directory, "unlabelled")).handle("backup", () => ok("x"));
    await sdk.start();
    await tron.connected(before + 1);
    await sdk.stop();
    assert.equal(tron.announcements[before]?.announcement.labels, undefined);
    assert.ok(!tron.announcementTexts[before]?.includes('"labels"'), "the announce frame as sent must not carry a labels key");
  });

  test("announces its labels on the first connection and again after the connection drops", async () => {
    tron.allowedLabels = ["env=prod", "region=eu"];
    try {
      const before = tron.announcements.length;
      const sdk = new Runner({
        url: tron.url,
        token: "worker-token",
        secretStore: new FileSecretStore(join(directory, "labelled")),
        labels: ["env=prod", "region=eu"],
      }).handle("backup", () => ok("x"));
      const sessions: string[] = [];
      sdk.on("connected", (session) => sessions.push(session.sessionId));
      await sdk.start();
      (await tron.connected(before + 1)).terminate();
      await tron.connected(before + 2);
      while (sessions.length < 2) await new Promise((resolve) => setTimeout(resolve, 10));
      await sdk.stop();
      assert.deepEqual(tron.announcements[before]?.announcement.labels, ["env=prod", "region=eu"], "first announcement");
      assert.deepEqual(tron.announcements[before + 1]?.announcement.labels, ["env=prod", "region=eu"], "announcement after the reconnect");
    } finally {
      tron.allowedLabels = [];
    }
  });

  test("fails start with AnnouncementRejectedError when Tron refuses a label the key does not allow", async () => {
    tron.allowedLabels = ["env=test"];
    try {
      const sdk = new Runner({ url: tron.url, token: "worker-token", secretStore: new FileSecretStore(join(directory, "refused")), labels: ["env=prod"] });
      const rejection = await sdk.handle("backup", () => ok("x")).start().then(
        () => undefined,
        (error: unknown) => error,
      );
      assert.ok(rejection instanceof AnnouncementRejectedError);
      assert.equal(rejection.kind, "announcement_rejected");
      assert.equal(rejection.reason, "invalid_announcement");
    } finally {
      tron.allowedLabels = [];
    }
  });
});
