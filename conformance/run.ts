// Runs every conformance scenario against every registered SDK adapter.
//
//   npm run conformance                       start Tron's local stack (make db-up / make dev) and run all
//   TRON_URL=http://127.0.0.1:8090 npm run conformance   attach to a running AUTH_MODE=dev Tron
//   npm run conformance -- --adapter reference-typescript --scenario drains
//   npm run conformance -- --list
//   --concurrency <n>                         cases run at once (default 8); 1 restores the strictly serial order
//   --registry <file>                        drive the adapters in this registry instead of conformance/adapters.json
//                                             (the release run points it at adapters built from packed artifacts)
import { spawnSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import type { AdapterSpec } from "./adapter-process.ts";
import { Convert, type AdapterCapability } from "../packages/typescript/src/generated/protocol.ts";
import { runnerUrl, ScenarioContext } from "./context.ts";
import { scenarios, type Scenario } from "./scenarios.ts";
import { serverCapabilities } from "./server-support.ts";
import { attachOrStart } from "./stack.ts";

const repoRoot = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const SCENARIO_TIMEOUT_MS = 90_000;
const DEFAULT_CONCURRENCY = 8;

function argument(name: string): string | undefined {
  const index = process.argv.indexOf(`--${name}`);
  return index === -1 ? undefined : process.argv[index + 1];
}

function loadAdapters(): AdapterSpec[] {
  const registry = argument("registry") ?? resolve(repoRoot, "conformance/adapters.json");
  return Convert.toAdapterRegistry(readFileSync(registry, "utf8")).adapters;
}

async function withTimeout(work: Promise<void>, label: string): Promise<void> {
  let timer: NodeJS.Timeout | undefined;
  const timeout = new Promise<never>((_, reject) => {
    timer = setTimeout(() => reject(new Error(`${label} exceeded ${SCENARIO_TIMEOUT_MS}ms`)), SCENARIO_TIMEOUT_MS);
  });
  try {
    await Promise.race([work, timeout]);
  } finally {
    clearTimeout(timer);
  }
}

const concurrency = Number(argument("concurrency") ?? DEFAULT_CONCURRENCY);
if (!Number.isInteger(concurrency) || concurrency < 1) {
  console.error("--concurrency takes a whole number of cases to run at once, at least 1");
  process.exit(2);
}
const adapterFilter = argument("adapter");
const scenarioFilter = argument("scenario");
const adapters = loadAdapters().filter((adapter) => !adapterFilter || adapter.name === adapterFilter);
const selected = scenarios.filter((scenario) => !scenarioFilter || scenario.name.includes(scenarioFilter));

if (process.argv.includes("--list")) {
  for (const adapter of adapters) {
    for (const scenario of selected) {
      const skip = scenario.requires !== undefined && !(adapter.capabilities ?? []).includes(scenario.requires);
      console.log(`${adapter.name}: ${scenario.name}${skip ? ` (skipped by capability: ${scenario.requires})` : ""}`);
    }
  }
  process.exit(0);
}
if (adapters.length === 0 || selected.length === 0) {
  console.error("no adapter/scenario matches the filters");
  process.exit(2);
}

// Builds every selected adapter that declares a build step, once, before any scenario launches it.
for (const adapter of adapters) {
  if (!adapter.build) continue;
  const [program, ...args] = adapter.build;
  console.log(`build ${adapter.name}: ${adapter.build.join(" ")}`);
  const built = spawnSync(program as string, args, { cwd: resolve(repoRoot, adapter.cwd), stdio: "inherit" });
  if (built.status !== 0) {
    console.error(`building adapter ${adapter.name} failed`);
    process.exit(2);
  }
}

const stack = await attachOrStart(repoRoot);
let serverSupports: AdapterCapability[];
try {
  serverSupports = await serverCapabilities(stack, runnerUrl(stack.baseUrl));
} catch (error) {
  await stack.stop();
  throw error;
}
console.log(`the Tron under test supports: ${serverSupports.length === 0 ? "no optional capabilities" : serverSupports.join(", ")}`);
let failures = 0;
let skipped = 0;

// Each case is its own dev user with its own adapter process, proxies and scratch directories, and most of its time is spent
// waiting on Tron's 5 s scheduler tick, so cases run side by side. A case prints its result when it finishes.
async function runCase(adapter: AdapterSpec, scenario: Scenario): Promise<void> {
  if (scenario.requires !== undefined && !(adapter.capabilities ?? []).includes(scenario.requires)) {
    skipped += 1;
    console.log(`skip ${adapter.name} / ${scenario.name} (skipped by capability: ${scenario.requires} is not declared in its registration)`);
    return;
  }
  if (scenario.serverLacks !== undefined && serverSupports.includes(scenario.serverLacks)) {
    skipped += 1;
    console.log(`skip ${adapter.name} / ${scenario.name} (skipped by capability: the Tron under test supports ${scenario.serverLacks})`);
    return;
  }
  if (scenario.requires !== undefined && scenario.serverLacks !== scenario.requires && !serverSupports.includes(scenario.requires)) {
    skipped += 1;
    console.log(`skip ${adapter.name} / ${scenario.name} (skipped by capability: the Tron under test does not support ${scenario.requires})`);
    return;
  }
  const context = new ScenarioContext(stack, adapter, repoRoot);
  const started = Date.now();
  try {
    await withTimeout(scenario.run(context), scenario.name);
    context.assertNoAdapterErrors();
    console.log(`ok   ${adapter.name} / ${scenario.name} (${Date.now() - started}ms)`);
  } catch (error) {
    failures += 1;
    const detail = `     ${error instanceof Error ? error.message : String(error)}`.replaceAll("\n", "\n     ");
    console.log(`FAIL ${adapter.name} / ${scenario.name} (${Date.now() - started}ms)\n${detail}`);
  } finally {
    await context.release();
  }
}

const cases = adapters.flatMap((adapter) => selected.map((scenario) => ({ adapter, scenario })));
try {
  let next = 0;
  const worker = async (): Promise<void> => {
    for (let index = next++; index < cases.length; index = next++) {
      const { adapter, scenario } = cases[index] as (typeof cases)[number];
      await runCase(adapter, scenario);
    }
  };
  await Promise.all(Array.from({ length: Math.min(concurrency, cases.length) }, worker));
} finally {
  await stack.stop();
}
const skippedNote = skipped === 0 ? "" : `; ${skipped} case(s) skipped by capability`;
console.log(failures === 0 ? `conformance passed${skippedNote}` : `${failures} conformance scenario(s) failed${skippedNote}`);
process.exit(failures === 0 ? 0 : 1);
