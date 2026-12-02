// ADR-2 structural gate: known JSON shapes must cross through the generated typed bindings.
// Scans every first-party script in the repository, tests and conformance tooling included, and every
// Go, Python, C# and Rust file (tools/adr2-gate/foreign.ts).
//   node tools/check-adr2.ts
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { scanForeignRepository, scanRepository } from "./adr2-gate/run.ts";
import { LANGUAGES, type Language } from "./adr2-gate/foreign.ts";
import { render } from "./render.ts";

// A ratchet: the number of `adr2-opaque` exception markers in the repository. A new exception
// means raising this number in the same diff, where a reviewer sees it; removing one means
// lowering it. Exceptions are only for genuinely opaque passthrough and schema-generation inputs.
// Counts exceptions in every language.
const EXPECTED_EXCEPTIONS = 3;

// A ratchet per language: the untyped JSON trees, hand-written JSON and replacements inside serialized
// JSON that the Go, Python, C# and Rust code still carries. It only goes down: a new finding fails the
// gate, and removing one fails it until the number here is lowered to match in the same diff.
const EXPECTED_DEBT: Record<Language, number> = {
  go: 0,
  python: 5,
  dotnet: 1,
  rust: 8,
};

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const emitted = new Set((await render()).keys());
const scan = scanRepository(root, emitted);
const foreign = scanForeignRepository(root, emitted);
const describe = (finding: { file: string; line: number; rule: string; message: string }) => `${finding.file}:${finding.line}  [${finding.rule}] ${finding.message}`;
const problems = [...scan.findings, ...foreign.problems].map(describe);
for (const language of LANGUAGES) {
  const debt = foreign.debt.filter((finding) => finding.language === language);
  if (debt.length > EXPECTED_DEBT[language]) {
    problems.push(
      `${language} has ${debt.length} untyped-JSON finding(s) but tools/check-adr2.ts allows ${EXPECTED_DEBT[language]}; ` +
        "go through the generated bindings instead (the new one is among these):",
      ...debt.map((finding) => `  ${describe(finding)}`),
    );
  } else if (debt.length < EXPECTED_DEBT[language]) {
    problems.push(`${language} has ${debt.length} untyped-JSON finding(s), fewer than the ${EXPECTED_DEBT[language]} tools/check-adr2.ts allows: lower EXPECTED_DEBT.${language} to ${debt.length}`);
  }
}
const exceptions = scan.exceptions + foreign.exceptions;
if (exceptions !== EXPECTED_EXCEPTIONS) {
  problems.push(
    `the repository has ${exceptions} adr2-opaque exception(s) but tools/check-adr2.ts allows ${EXPECTED_EXCEPTIONS}: ` +
      "set EXPECTED_EXCEPTIONS to match, and justify any increase in review",
  );
}
if (problems.length > 0) {
  console.error(`ADR-2 structural gate failed:\n  ${problems.join("\n  ")}`);
  process.exit(1);
}
const counted = LANGUAGES.map((language) => `${language} ${EXPECTED_DEBT[language]}`).join(", ");
console.log(`ADR-2 structural gate passed (${exceptions} justified exception(s); counted debt: ${counted})`);
