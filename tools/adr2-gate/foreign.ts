// The ADR-2 gate for the SDKs not written in TypeScript: Go, Python, C# and Rust, tests and tooling
// included. There is no type checker to ask here, so each rule matches a construct that only exists to
// handle a JSON document outside the generated bindings: an untyped tree (`map[string]any`,
// `json.loads` into a dict, `JsonDocument`/`JsonNode`, `serde_json::Value`/`json!`), JSON text typed by
// hand, or a string replacement performed inside serialized JSON.
//
// Source is lexed first, so a rule sees code only as code and a string only as its decoded contents:
// a pattern in a comment is never a finding, and a JSON literal is found however it is quoted (escaped,
// raw, verbatim, backtick). Existing debt is counted per language and capped by a ratchet in
// tools/check-adr2.ts; a justified, counted `adr2-opaque` comment exempts a line, as in the TypeScript gate.

export const LANGUAGES = ["go", "python", "dotnet", "rust"] as const;
export type Language = (typeof LANGUAGES)[number];

export const FOREIGN_RULES = [
  "untyped-json-tree",
  "hand-written-json",
  "json-text-replacement",
  "bad-exception",
  "unused-exception",
] as const;
export type ForeignRule = (typeof FOREIGN_RULES)[number];

export interface ForeignFinding {
  file: string;
  line: number;
  language: Language;
  rule: ForeignRule;
  message: string;
}

export interface ForeignScan {
  /** Rule findings that count against a language's ratchet. */
  debt: ForeignFinding[];
  /** Malformed or unused exception markers: these fail the gate outright. */
  problems: ForeignFinding[];
  /** How many `adr2-opaque` exception markers the scanned files carry. */
  exceptions: number;
}

export function languageOf(path: string): Language | undefined {
  if (path.endsWith(".go")) return "go";
  if (path.endsWith(".py")) return "python";
  if (path.endsWith(".cs")) return "dotnet";
  if (path.endsWith(".rs")) return "rust";
  return undefined;
}

// ---------------------------------------------------------------------------------------------------
// Lexer: splits a file into code, string and comment tokens. Strings carry their decoded contents.

type TokenKind = "code" | "string" | "comment";
interface Token {
  kind: TokenKind;
  /** For a string: the decoded contents. Otherwise the source text. */
  text: string;
  line: number;
  /** The source line the token ends on (a string's decoded contents may hold escaped newlines). */
  endLine: number;
}

function lex(source: string, language: Language): Token[] {
  const tokens: Token[] = [];
  let line = 1;
  let i = 0;
  let codeStart = 0;
  let codeLine = 1;
  const flushCode = (end: number) => {
    if (end > codeStart) {
      const text = source.slice(codeStart, end);
      tokens.push({ kind: "code", text, line: codeLine, endLine: codeLine + (text.match(/\n/g)?.length ?? 0) });
    }
  };
  const advance = (to: number) => {
    for (let k = i; k < to; k++) if (source[k] === "\n") line++;
    i = to;
  };
  const push = (kind: TokenKind, start: number, end: number, text: string) => {
    flushCode(start);
    const startLine = line;
    advance(end);
    tokens.push({ kind, text, line: startLine, endLine: line });
    codeStart = i;
    codeLine = line;
  };
  const indexOrEnd = (needle: string, from: number) => {
    const at = source.indexOf(needle, from);
    return at < 0 ? source.length : at;
  };
  /** A quoted string with backslash escapes, starting at the opening quote. Returns [end, contents]. */
  const escaped = (start: number, quote: string): [number, string] => {
    let k = start + 1;
    let text = "";
    while (k < source.length && source[k] !== quote) {
      if (source[k] === "\\" && k + 1 < source.length) {
        const next = source[k + 1]!;
        text += next === "n" ? "\n" : next === "t" ? "\t" : next;
        k += 2;
      } else {
        if (source[k] === "\n" && language !== "rust" && language !== "python") break;
        text += source[k];
        k++;
      }
    }
    return [Math.min(k + 1, source.length), text];
  };

  while (i < source.length) {
    const c = source[i]!;
    const rest = (n: number) => source.slice(i, i + n);
    const lineComment = language === "python" ? c === "#" : rest(2) === "//";
    if (lineComment) {
      const end = indexOrEnd("\n", i);
      push("comment", i, end, source.slice(i, end));
      continue;
    }
    if (language !== "python" && rest(2) === "/*") {
      const end = Math.min(indexOrEnd("*/", i + 2) + 2, source.length);
      push("comment", i, end, source.slice(i, end));
      continue;
    }
    const previous = i > 0 ? source[i - 1]! : " ";
    const atWordStart = !/[\w]/.test(previous);

    if (language === "go") {
      if (c === "`") {
        const end = Math.min(indexOrEnd("`", i + 1) + 1, source.length);
        push("string", i, end, source.slice(i + 1, end - 1));
        continue;
      }
      if (c === '"' || c === "'") {
        const [end, text] = escaped(i, c);
        push("string", i, end, text);
        continue;
      }
    }

    if (language === "rust") {
      const raw = /^b?r(#*)"/.exec(source.slice(i, i + 260));
      if (raw && atWordStart) {
        const close = `"${raw[1]}`;
        const open = i + raw[0].length;
        const at = indexOrEnd(close, open);
        push("string", i, Math.min(at + close.length, source.length), source.slice(open, at));
        continue;
      }
      if ((c === '"' || (c === "b" && source[i + 1] === '"')) && (c === '"' || atWordStart)) {
        const quoteAt = c === '"' ? i : i + 1;
        const [end, text] = escaped(quoteAt, '"');
        push("string", i, end, text);
        continue;
      }
      if (c === "'") {
        // A char literal; anything else after a quote is a lifetime and stays code.
        const char = /^'(\\(x[0-9a-fA-F]{2}|u\{[0-9a-fA-F]+\}|.)|[^\\'\n])'/.exec(source.slice(i, i + 16));
        if (char) {
          push("string", i, i + char[0].length, char[1]!);
          continue;
        }
      }
    }

    if (language === "dotnet") {
      const prefix = /^(\$*@\$*|\$+)?("""+|")/.exec(source.slice(i, i + 16));
      if (prefix && (c === '"' || atWordStart)) {
        const modifiers = prefix[1] ?? "";
        const quotes = prefix[2]!;
        const open = i + prefix[0].length;
        const interpolated = modifiers.includes("$");
        const unbrace = (text: string) => (interpolated && quotes === '"' ? text.replace(/\{\{/g, "{").replace(/\}\}/g, "}") : text);
        if (quotes.length >= 3) {
          const at = indexOrEnd(quotes, open);
          push("string", i, Math.min(at + quotes.length, source.length), source.slice(open, at));
        } else if (modifiers.includes("@")) {
          let k = open;
          let text = "";
          while (k < source.length) {
            if (source[k] === '"' && source[k + 1] === '"') {
              text += '"';
              k += 2;
            } else if (source[k] === '"') break;
            else text += source[k++];
          }
          push("string", i, Math.min(k + 1, source.length), unbrace(text));
        } else {
          const [end, text] = escaped(open - 1, '"');
          push("string", i, end, unbrace(text));
        }
        continue;
      }
      if (c === "'") {
        const char = /^'(\\(u[0-9a-fA-F]{4}|x[0-9a-fA-F]{1,4}|.)|[^\\'\n])'/.exec(source.slice(i, i + 12));
        if (char) {
          push("string", i, i + char[0].length, char[1]!);
          continue;
        }
      }
    }

    if (language === "python") {
      const prefix = /^([rRbBuUfF]{0,2})('''|"""|'|")/.exec(source.slice(i, i + 6));
      if (prefix && (prefix[1] === "" || atWordStart)) {
        const isRaw = /[rR]/.test(prefix[1]!);
        const quotes = prefix[2]!;
        const open = i + prefix[0].length;
        if (quotes.length === 3) {
          const at = indexOrEnd(quotes, open);
          push("string", i, Math.min(at + 3, source.length), source.slice(open, at));
        } else if (isRaw) {
          const at = Math.min(indexOrEnd(quotes, open), indexOrEnd("\n", open));
          push("string", i, Math.min(at + 1, source.length), source.slice(open, at));
        } else {
          const [end, text] = escaped(open - 1, quotes);
          push("string", i, end, text);
        }
        continue;
      }
    }

    advance(i + 1);
  }
  flushCode(source.length);
  return tokens;
}

// ---------------------------------------------------------------------------------------------------
// Rules

/** A JSON object opened by hand: `{"key":` (the same test the TypeScript gate applies to strings). */
const HAND_JSON_OBJECT = /\{\s*"[^"\\\n]*"\s*:/;
const HAND_JSON_ARRAY = /^\s*\[\s*(\{|")[\s\S]*\]\s*$/;
/** A JSON member typed by hand: `"status":"applied"`, `"count": 2`. */
const HAND_JSON_MEMBER = /"[^"\\\n]+"\s*:\s*("|\{|\[|-?\d|true\b|false\b|null\b)/;

interface TreeRule {
  pattern: RegExp;
  message: string;
  /** Code that, immediately before a match, makes it the sanctioned generated path. */
  allowedAfter?: RegExp;
}

const UNTYPED_TREES: Record<Language, TreeRule[]> = {
  go: [
    { pattern: /\bmap\[string\]\s*(any|interface\s*\{\s*\})(?!\w)/g, message: "`map[string]any` is an untyped JSON object: decode into the generated type" },
    { pattern: /(?<!map\[string\]\s*)\binterface\s*\{\s*\}/g, message: "`interface{}` is an untyped JSON value: decode into the generated type" },
  ],
  python: [
    {
      pattern: /\bjson\s*\.\s*loads?\s*\(/g,
      message: "`json.loads` builds an untyped dict: hand it straight to a generated `*from_dict` decoder",
      // The generated Python bindings decode a dict, so `x_from_dict(json.loads(text))` is the typed path.
      allowedAfter: /from_dict\s*\(\s*$/,
    },
    { pattern: /\bfrom\s+json\s+import\b[^\n]*\bloads?\b/g, message: "importing `json.loads` under another name still builds an untyped dict" },
  ],
  dotnet: [
    { pattern: /\b(JsonDocument|JsonNode|JsonObject|JsonArray|JsonElement|JObject|JToken|JArray)\b/g, message: "a JSON DOM (`JsonDocument`, `JsonNode`, `JsonElement`, ...) reads a known shape without its generated type" },
  ],
  rust: [
    { pattern: /\bserde_json\s*::\s*(Value|Map|json)\b/g, message: "`serde_json::Value`/`json!` is an untyped JSON tree: use the generated type" },
    { pattern: /\buse\s+serde_json\s*::\s*\{[^}]*\b(Value|Map|json)\b[^}]*\}/g, message: "importing `serde_json::Value`/`json!` brings in an untyped JSON tree" },
    { pattern: /(?<![\w:])json!\s*[({[]/g, message: "`json!` builds an untyped JSON tree: build the generated type and serialize it" },
  ],
};

/** Languages whose string literals are checked for hand-typed JSON and textual surgery on serialized JSON. */
const LITERAL_LANGUAGES: ReadonlySet<Language> = new Set(["go", "dotnet", "rust"]);
/** Code just before a string literal that makes it the pattern of a replacement (method form, or after the subject argument). */
const REPLACE_CALL = /(\.\s*(Replace|replace|replacen)\s*\(|\b(strings\s*\.\s*(Replace|ReplaceAll)|Regex\s*\.\s*Replace)\s*\([^()"`]*,)\s*$/;
const SERIALIZED_RECEIVER = /(ToJson|Serialize\w*|to_string\w*|to_vec\w*|Marshal\w*)\s*\([^\n]*$/;

// Exception markers: a comment holding the word adr2-opaque, a colon and a reason exempts the line it
// ends, or, alone on its line, the next line that holds code. The `-file` form (adr2-opaque-file) in the
// file's leading comments exempts the whole file. A marker needs a reason, and a marker that exempts
// nothing is itself a finding.
const MARKER = /adr2-opaque(-file)?:(.*)/;
const MIN_REASON_LENGTH = 20;

interface Marker {
  line: number;
  /** The code line it exempts; 0 for a whole-file marker. */
  target: number;
  used: boolean;
}

export function scanForeignSource(file: string, language: Language, source: string): ForeignScan {
  const tokens = lex(source, language);
  const debt: ForeignFinding[] = [];
  const problems: ForeignFinding[] = [];
  const finding = (line: number, rule: ForeignRule, message: string): ForeignFinding => ({ file, line, language, rule, message });

  // Code lines, and the code text of each token joined so a pattern spanning a string-free region reads whole.
  const codeLines = new Set<number>();
  for (const token of tokens) {
    if (token.kind === "comment") continue;
    if (token.kind === "string") {
      for (let line = token.line; line <= token.endLine; line++) codeLines.add(line);
      continue;
    }
    token.text.split("\n").forEach((text, offset) => {
      if (text.trim() !== "") codeLines.add(token.line + offset);
    });
  }

  const markers: Marker[] = [];
  let seenCode = false;
  for (const token of tokens) {
    if (token.kind !== "comment") {
      if (token.text.trim() !== "") seenCode = true;
      continue;
    }
    const match = MARKER.exec(token.text);
    if (!match) continue;
    const wholeFile = match[1] !== undefined;
    const reason = (match[2] ?? "").replace(/\*\/\s*$/, "").trim();
    if (wholeFile && seenCode) {
      problems.push(finding(token.line, "bad-exception", "`adr2-opaque-file:` belongs in the file's leading comments"));
      continue;
    }
    if (reason.length < MIN_REASON_LENGTH) {
      problems.push(finding(token.line, "bad-exception", `an exception needs a reason of at least ${MIN_REASON_LENGTH} characters`));
      continue;
    }
    let target = 0;
    if (!wholeFile) {
      target = token.line;
      if (!codeLines.has(target)) {
        target = [...codeLines].filter((line) => line > token.line).sort((a, b) => a - b)[0] ?? -1;
      }
    }
    markers.push({ line: token.line, target, used: false });
  }

  const raw: ForeignFinding[] = [];
  // Untyped trees: matched in code, with every string blanked so a pattern never matches text.
  const code = tokens.map((token) => (token.kind === "code" ? token.text : `""${"\n".repeat(token.endLine - token.line)}`));
  const flat = code.join("");
  const lineAt = (offset: number) => (flat.slice(0, offset).match(/\n/g)?.length ?? 0) + 1;
  for (const rule of UNTYPED_TREES[language]) {
    for (const match of flat.matchAll(rule.pattern)) {
      if (rule.allowedAfter?.test(flat.slice(Math.max(0, match.index - 200), match.index))) continue;
      raw.push(finding(lineAt(match.index), "untyped-json-tree", rule.message));
    }
  }

  if (LITERAL_LANGUAGES.has(language)) {
    tokens.forEach((token, index) => {
      if (token.kind !== "string") return;
      const text = token.text;
      if (HAND_JSON_OBJECT.test(text) || HAND_JSON_ARRAY.test(text) || HAND_JSON_MEMBER.test(text)) {
        raw.push(finding(token.line, "hand-written-json", "hand-written JSON text: build the generated type and serialize it, or decode and compare typed values"));
        return;
      }
      const before = tokens[index - 1];
      if (before?.kind === "code" && REPLACE_CALL.test(before.text)) {
        const receiver = tokens.slice(Math.max(0, index - 4), index).map((candidate) => (candidate.kind === "code" ? candidate.text : '""')).join("");
        if (text.includes('"') || SERIALIZED_RECEIVER.test(receiver)) {
          raw.push(finding(token.line, "json-text-replacement", "string replacement inside serialized JSON: change the typed value before serializing it"));
        }
      }
    });
  }

  for (const candidate of raw) {
    const exemption = markers.find((marker) => marker.target === 0 || marker.target === candidate.line);
    if (exemption) exemption.used = true;
    else debt.push(candidate);
  }
  for (const marker of markers) {
    if (!marker.used) problems.push(finding(marker.line, "unused-exception", "this `adr2-opaque` exception exempts nothing; remove it"));
  }
  debt.sort((a, b) => a.line - b.line);
  return { debt, problems, exceptions: markers.length };
}

/** Scans every file in `files` (repository-relative path → source) whose extension names a language here. */
export function scanForeign(files: Iterable<[string, string]>): ForeignScan {
  const total: ForeignScan = { debt: [], problems: [], exceptions: 0 };
  for (const [file, source] of files) {
    const language = languageOf(file);
    if (!language) continue;
    const scan = scanForeignSource(file, language, source);
    total.debt.push(...scan.debt);
    total.problems.push(...scan.problems);
    total.exceptions += scan.exceptions;
  }
  return total;
}
