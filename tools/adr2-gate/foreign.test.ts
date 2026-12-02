// Fixtures for the Go, Python, C# and Rust rules. They are .txt files so the repository-wide scan,
// which reads every .go/.py/.cs/.rs file, does not see the deliberate violations.
import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { describe, it } from "node:test";
import { strict as assert } from "node:assert";
import { fileURLToPath } from "node:url";
import { scanForeign, scanForeignSource, type ForeignRule, type ForeignScan, type Language } from "./foreign.ts";

const here = dirname(fileURLToPath(import.meta.url));

function scan(name: string, language: Language): ForeignScan {
  return scanForeignSource(`${name}.fixture`, language, readFileSync(resolve(here, "fixtures", `foreign-${name}.txt`), "utf8"));
}

function found(result: ForeignScan): [number, ForeignRule][] {
  return [...result.debt, ...result.problems].map((finding) => [finding.line, finding.rule] as [number, ForeignRule]).sort(([a], [b]) => a - b);
}

function expectFindings(name: string, language: Language, expected: [number, ForeignRule][]): void {
  it(`${name} (${language}) yields ${expected.length === 0 ? "nothing" : expected.map(([line, rule]) => `${rule}@${line}`).join(", ")}`, () => {
    assert.deepEqual(found(scan(name, language)), expected);
  });
}

describe("ADR-2 gate for Go, Python, C# and Rust", () => {
  expectFindings("go-untyped", "go", [[2, "untyped-json-tree"], [6, "untyped-json-tree"], [8, "untyped-json-tree"]]);
  expectFindings("go-hand-json", "go", [[2, "hand-written-json"], [6, "hand-written-json"], [9, "json-text-replacement"]]);
  expectFindings("python-loads", "python", [[2, "untyped-json-tree"], [6, "untyped-json-tree"]]);
  expectFindings("dotnet-dom", "dotnet", [[3, "untyped-json-tree"], [4, "untyped-json-tree"]]);
  // Line 3 is the `.ToJson().Replace("\"unchanged\"", ...)` frame once built in DeclarationTests.cs.
  expectFindings("dotnet-replace", "dotnet", [[3, "json-text-replacement"], [4, "hand-written-json"], [5, "hand-written-json"], [6, "hand-written-json"], [7, "json-text-replacement"]]);
  expectFindings("rust-value", "rust", [[1, "untyped-json-tree"], [4, "untyped-json-tree"], [5, "untyped-json-tree"]]);
  // Line 4 is the `text.contains(r#""status":"…""#)` assertion once in session.rs.
  expectFindings("rust-hand-json", "rust", [[4, "hand-written-json"], [5, "hand-written-json"], [6, "json-text-replacement"], [7, "json-text-replacement"]]);
  expectFindings("clean-go", "go", []);
  expectFindings("clean-rust", "rust", []);
  expectFindings("clean-dotnet", "dotnet", []);
  expectFindings("clean-python", "python", []);

  it("lets a justified exception through, and flags unjustified, misplaced or unused ones", () => {
    const result = scan("exception", "go");
    assert.equal(result.exceptions, 3);
    assert.deepEqual(found(result), [[4, "untyped-json-tree"], [4, "bad-exception"], [9, "unused-exception"], [12, "bad-exception"]]);
    assert.deepEqual(result.debt.map((finding) => finding.line), [4]);
  });

  it("lets a whole-file exception through when it sits in the leading comments", () => {
    const result = scan("exception-file", "go");
    assert.equal(result.exceptions, 1);
    assert.deepEqual(found(result), []);
  });

  it("picks the language from the file extension and skips everything else", () => {
    const source = "var frame map[string]any\n";
    const result = scanForeign([["a.go", source], ["b.txt", source], ["c.md", source]]);
    assert.deepEqual(result.debt.map((finding) => [finding.file, finding.language]), [["a.go", "go"]]);
  });
});
