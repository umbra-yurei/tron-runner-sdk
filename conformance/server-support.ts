// Which optional protocol features the Tron under test speaks, found by asking it over its own runner channel. A release
// run proves the SDKs against the Tron production runs, which can be older than the SDKs' newest feature; a scenario
// for a feature that Tron lacks is then skipped by capability instead of failing.
import { WebSocket } from "ws";
import { Convert, type AdapterCapability } from "../packages/typescript/src/generated/protocol.ts";
import { PROTOCOL_VERSION } from "../packages/typescript/src/generated/protocol-version.ts";
import type { Stack } from "./stack.ts";
import { TronUser } from "./tron-client.ts";

const PROBE_TIMEOUT_MS = 15_000;
const PROBE_HANDLER_KEY = "conformance-capability-probe";

/** The capabilities `stack`'s Tron supports. */
export async function serverCapabilities(stack: Stack, runnerUrl: string): Promise<AdapterCapability[]> {
  if (!(await takesDeclarations(stack, runnerUrl))) return [];
  return (await takesManualDeclarations(stack, runnerUrl)) ? ["declarations", "manual_declarations"] : ["declarations"];
}

/**
 * Announces with an empty `jobs` list on a fresh worker key. A Tron that takes declarations answers `announced` and
 * changes no job; one that does not decodes no `jobs` field and answers `protocol_error`.
 */
async function takesDeclarations(stack: Stack, runnerUrl: string): Promise<boolean> {
  const user = new TronUser(stack.baseUrl, `conformance-probe-${Date.now()}`);
  const token = await user.createWorkerKey("capability probe");
  const socket = new WebSocket(runnerUrl);
  try {
    return await new Promise<boolean>((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error(`Tron did not answer the capability probe within ${PROBE_TIMEOUT_MS}ms`)), PROBE_TIMEOUT_MS);
      const settle = (outcome: () => void) => {
        clearTimeout(timer);
        outcome();
      };
      socket.once("error", (error) => settle(() => reject(error)));
      socket.once("open", () => socket.send(Convert.authenticateFrameToJson({ type: "authenticate", token })));
      socket.on("message", (data) => {
        const text = data.toString();
        switch (Convert.toServerFrameTag(text).type) {
          case "authenticated":
            socket.send(
              Convert.announceFrameToJson({
                type: "announce",
                announcement: { handler_keys: [PROBE_HANDLER_KEY], jobs: [], protocol_version: PROTOCOL_VERSION },
              }),
            );
            return;
          case "announced":
            Convert.toAnnouncedFrame(text);
            return settle(() => resolve(true));
          case "protocol_error": {
            const { reason } = Convert.toProtocolErrorFrame(text);
            if (reason === "malformed_message") return settle(() => resolve(false));
            return settle(() => reject(new Error(`Tron refused the capability probe's announcement: ${reason}`)));
          }
          default:
            return settle(() => reject(new Error(`unexpected frame during the capability probe: ${text}`)));
        }
      });
    });
  } finally {
    socket.close();
  }
}

/** Announces one manual job. A declaration-capable Tron from before manual schedules rejects the frame as malformed. */
async function takesManualDeclarations(stack: Stack, runnerUrl: string): Promise<boolean> {
  const user = new TronUser(stack.baseUrl, `conformance-manual-probe-${Date.now()}`);
  const token = await user.createWorkerKey("manual declaration capability probe");
  const socket = new WebSocket(runnerUrl);
  try {
    return await new Promise<boolean>((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error(`Tron did not answer the manual declaration capability probe within ${PROBE_TIMEOUT_MS}ms`)), PROBE_TIMEOUT_MS);
      const settle = (outcome: () => void) => {
        clearTimeout(timer);
        outcome();
      };
      socket.once("error", (error) => settle(() => reject(error)));
      socket.once("open", () => socket.send(Convert.authenticateFrameToJson({ type: "authenticate", token })));
      socket.on("message", (data) => {
        const text = data.toString();
        switch (Convert.toServerFrameTag(text).type) {
          case "authenticated":
            socket.send(
              Convert.announceFrameToJson({
                type: "announce",
                announcement: {
                  handler_keys: [PROBE_HANDLER_KEY],
                  jobs: [{ name: "conformance manual capability probe", handler_key: PROBE_HANDLER_KEY, manual: true }],
                  protocol_version: PROTOCOL_VERSION,
                },
              }),
            );
            return;
          case "announced": {
            const result = Convert.toAnnouncedFrame(text).jobs?.[0];
            if (result?.outcome.status === "applied" || result?.outcome.status === "unchanged") return settle(() => resolve(true));
            return settle(() => reject(new Error(`Tron refused the manual declaration capability probe: ${text}`)));
          }
          case "protocol_error": {
            const { reason } = Convert.toProtocolErrorFrame(text);
            if (reason === "malformed_message") return settle(() => resolve(false));
            return settle(() => reject(new Error(`Tron refused the manual declaration capability probe: ${reason}`)));
          }
          default:
            return settle(() => reject(new Error(`unexpected frame during the manual declaration capability probe: ${text}`)));
        }
      });
    });
  } finally {
    socket.close();
  }
}
