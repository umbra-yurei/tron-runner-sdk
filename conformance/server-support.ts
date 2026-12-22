// Which optional protocol features the Tron under test speaks, found by asking it over its own runner channel. A release
// run proves the SDKs against the Tron production runs, which can be older than the SDKs' newest feature; a scenario
// for a feature that Tron lacks is then skipped by capability instead of failing.
import { randomUUID } from "node:crypto";
import { WebSocket } from "ws";
import { Convert, type AdapterCapability, type JobDeclaration, type ServerFrameKind } from "../packages/typescript/src/generated/protocol.ts";
import { PROTOCOL_VERSION } from "../packages/typescript/src/generated/protocol-version.ts";
import type { Stack } from "./stack.ts";
import { TronUser } from "./tron-client.ts";

const PROBE_TIMEOUT_MS = 15_000;
const PROBE_HANDLER_KEY = "conformance-capability-probe";

/**
 * One frame only a Tron with the feature can decode; one without it answers `protocol_error` `malformed_message`.
 * `understood` says whether Tron's answer to it, of kind `kind`, is the one a Tron with the feature gives.
 */
interface Probe {
  feature: AdapterCapability;
  frame: string;
  understood(kind: ServerFrameKind, answer: string): boolean;
}

/** An empty `jobs` list changes no job. */
const DECLARATIONS: Probe = {
  feature: "declarations",
  frame: announcing([]),
  understood: (kind) => kind === "announced",
};

const MANUAL_DECLARATIONS: Probe = {
  feature: "manual_declarations",
  frame: announcing([{ name: "conformance manual capability probe", handler_key: PROBE_HANDLER_KEY, manual: true }]),
  understood: (kind, answer) => {
    if (kind !== "announced") return false;
    const status = Convert.toAnnouncedFrame(answer).jobs?.[0]?.outcome.status;
    return status === "applied" || status === "unchanged";
  },
};

/** A checkpoint for a delivery that does not exist writes nothing. */
const RUN_STATE: Probe = {
  feature: "run_state",
  frame: Convert.checkpointFrameToJson({ type: "checkpoint", delivery_id: randomUUID(), secret: "none was issued", state: "" }),
  understood: (kind, answer) => kind === "checkpoint_refused" && Convert.toCheckpointRefusedFrame(answer).reason === "unknown_delivery",
};

function announcing(jobs: JobDeclaration[]): string {
  return Convert.announceFrameToJson({
    type: "announce",
    announcement: { handler_keys: [PROBE_HANDLER_KEY], jobs, protocol_version: PROTOCOL_VERSION },
  });
}

/** The capabilities `stack`'s Tron supports. */
export async function serverCapabilities(stack: Stack, runnerUrl: string): Promise<AdapterCapability[]> {
  const supported: AdapterCapability[] = [];
  for (const probe of [DECLARATIONS, MANUAL_DECLARATIONS, RUN_STATE]) {
    if (await supports(probe, stack, runnerUrl)) supported.push(probe.feature);
  }
  return supported;
}

/** Sends the probe's frame right after authenticating with a fresh user's worker key, and reads Tron's answer. */
async function supports(probe: Probe, stack: Stack, runnerUrl: string): Promise<boolean> {
  const user = new TronUser(stack.baseUrl, `conformance-probe-${randomUUID()}`);
  const token = await user.createWorkerKey("capability probe");
  const socket = new WebSocket(runnerUrl);
  try {
    return await new Promise<boolean>((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error(`Tron did not answer the ${probe.feature} probe within ${PROBE_TIMEOUT_MS}ms`)), PROBE_TIMEOUT_MS);
      const settle = (outcome: () => void) => {
        clearTimeout(timer);
        outcome();
      };
      socket.once("error", (error) => settle(() => reject(error)));
      socket.once("open", () => socket.send(Convert.authenticateFrameToJson({ type: "authenticate", token })));
      socket.on("message", (data) => {
        const text = data.toString();
        const kind = Convert.toServerFrameTag(text).type;
        if (kind === "authenticated") return socket.send(probe.frame);
        if (kind === "protocol_error" && Convert.toProtocolErrorFrame(text).reason === "malformed_message") return settle(() => resolve(false));
        if (probe.understood(kind, text)) return settle(() => resolve(true));
        return settle(() => reject(new Error(`unexpected answer to the ${probe.feature} probe: ${text}`)));
      });
    });
  } finally {
    socket.close();
  }
}
