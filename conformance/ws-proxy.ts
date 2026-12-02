// A WebSocket pass-through between an SDK and Tron. It exists to provoke two things a
// well-behaved SDK against a healthy Tron never sees:
// a dropped connection (reconnect), an `accept` that reaches Tron after the delivery timeout (accept_refused),
// a `work` frame for a handler key the runner never registered (unknown_handler), and an `announced` frame carrying
// per-job values a newer Tron may send that the SDK does not know.
import { createServer as createHttpsServer, type Server } from "node:https";
import { WebSocket, WebSocketServer, type RawData } from "ws";
import { Convert, type AnnouncedFrame, type RunnerFrameKind, type ServerFrameKind, type WorkFrame } from "../packages/typescript/src/generated/protocol.ts";

export interface ProxyOptions {
  /** Milliseconds to hold a runner-to-Tron frame of this kind before forwarding it. */
  holdRunnerFrame?: (kind: RunnerFrameKind) => number;
  /** Milliseconds to hold a Tron-to-runner frame of this kind before forwarding it. */
  holdServerFrame?: (kind: ServerFrameKind) => number;
  /** Replaces every `work` frame on its way to the runner, e.g. to name a handler key the runner has no handler for. */
  rewriteWork?: (frame: WorkFrame) => WorkFrame;
  /** Replaces every `announced` frame on its way to the runner, e.g. to answer a declaration with an outcome the SDK does not know. */
  rewriteAnnounced?: (frame: AnnouncedFrame) => AnnouncedFrame;
  /** Serve wss:// with this key and certificate instead of ws://. */
  tls?: { key: Buffer; certificate: Buffer };
}

export class RunnerProxy {
  readonly url: string;
  private readonly server: WebSocketServer;
  private readonly pairs = new Set<{ client: WebSocket; upstream: WebSocket }>();
  private connectionTotal = 0;

  private readonly secure: Server | undefined;

  private constructor(server: WebSocketServer, secure: Server | undefined, url: string) {
    this.server = server;
    this.secure = secure;
    this.url = url;
  }

  static async start(upstreamUrl: string, options: ProxyOptions = {}): Promise<RunnerProxy> {
    const secure = options.tls ? createHttpsServer({ key: options.tls.key, cert: options.tls.certificate }) : undefined;
    const server = secure ? new WebSocketServer({ server: secure }) : new WebSocketServer({ host: "127.0.0.1", port: 0 });
    if (secure) await new Promise<void>((resolve) => secure.listen(0, "127.0.0.1", () => resolve()));
    else await new Promise<void>((resolve) => server.once("listening", () => resolve()));
    const address = (secure ?? server).address();
    if (typeof address === "string" || address === null) throw new Error("proxy did not bind a TCP port");
    const upstream = new URL(upstreamUrl);
    const proxy = new RunnerProxy(server, secure, `${secure ? "wss" : "ws"}://127.0.0.1:${address.port}${upstream.pathname}`);
    server.on("connection", (client) => proxy.pair(client, upstreamUrl, options));
    return proxy;
  }

  get connections(): number {
    return this.connectionTotal;
  }

  /** Closes every live connection as a network fault would. */
  dropConnections(): void {
    for (const { client, upstream } of this.pairs) {
      client.terminate();
      upstream.terminate();
    }
  }

  async close(): Promise<void> {
    this.dropConnections();
    await new Promise<void>((resolve) => this.server.close(() => resolve()));
    this.secure?.closeAllConnections();
    if (this.secure) await new Promise<void>((resolve) => this.secure?.close(() => resolve()));
  }

  private pair(client: WebSocket, upstreamUrl: string, options: ProxyOptions): void {
    this.connectionTotal += 1;
    const upstream = new WebSocket(upstreamUrl);
    const pair = { client, upstream };
    this.pairs.add(pair);
    const queued: Array<{ data: RawData; binary: boolean }> = [];
    const forward = (data: RawData, binary: boolean) => {
      const delay = binary ? 0 : (options.holdRunnerFrame?.(Convert.toRunnerFrameTag(data.toString()).type) ?? 0);
      const send = () => {
        if (upstream.readyState === WebSocket.OPEN) upstream.send(data, { binary });
      };
      if (delay > 0) setTimeout(send, delay);
      else send();
    };
    client.on("message", (data, binary) => {
      if (upstream.readyState === WebSocket.OPEN) forward(data, binary);
      else queued.push({ data, binary });
    });
    upstream.on("open", () => {
      for (const frame of queued.splice(0)) forward(frame.data, frame.binary);
    });
    upstream.on("message", (data, binary) => {
      const kind = binary ? undefined : Convert.toServerFrameTag(data.toString()).type;
      const delay = kind === undefined ? 0 : (options.holdServerFrame?.(kind) ?? 0);
      const outgoing =
        kind === "work" && options.rewriteWork
          ? Convert.workFrameToJson(options.rewriteWork(Convert.toWorkFrame(data.toString())))
          : kind === "announced" && options.rewriteAnnounced
            ? Convert.announcedFrameToJson(options.rewriteAnnounced(Convert.toAnnouncedFrame(data.toString())))
            : data;
      const send = () => {
        if (client.readyState === WebSocket.OPEN) client.send(outgoing, { binary });
      };
      if (delay > 0) setTimeout(send, delay);
      else send();
    });
    const end = () => {
      this.pairs.delete(pair);
      client.terminate();
      upstream.terminate();
    };
    client.on("close", end);
    upstream.on("close", end);
    client.on("error", end);
    upstream.on("error", end);
  }
}
