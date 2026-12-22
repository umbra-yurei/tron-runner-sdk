import type { quicktype } from "quicktype-core";

type SupportedLanguage = NonNullable<Parameters<typeof quicktype>[0]["lang"]>;

export interface ProtocolInfo {
  protocol: string;
  document: string;
  /** The WebSocket channel address the document publishes, relative to the Tron base URL. */
  channel: string;
}

// Where each language's generated bindings land. Language package tasks may
// move a directory; change it here and re-run `npm run generate`.
export interface Target {
  language: string;
  quicktypeLanguage: SupportedLanguage;
  rendererOptions: Record<string, string | boolean>;
  directory: string;
  bindingsFile: string;
  versionFile: string;
  /** Comment prefix for the generated-file banner. */
  comment: string;
  versionSource: (info: ProtocolInfo) => string;
  /** Adjusts the generator's output where it cannot express the wire contract itself. */
  postProcess?: (source: string) => string;
}

// Enums whose values Tron adds without a new protocol version: the per-job outcome of an `announce`
// (`Status`) and why a declaration was refused (`JobDeclarationRefusal`). A value the SDK does not
// know must decode as an "unknown" value of the enum, never fail the frame: an `announced` frame
// that does not decode leaves the runner unannounced. Each language's post-processing opens exactly
// these enums, and fails generation if one of them is no longer where it expects it.
const OPEN_ENUMS = ["Status", "JobDeclarationRefusal"] as const;

function replaceOnce(source: string, pattern: RegExp, replacement: string, what: string): string {
  if (!pattern.test(source)) throw new Error(`post-processing: ${what} not found in the generated bindings`);
  return source.replace(pattern, replacement);
}

function escape(name: string): string {
  return name.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

// Rust: a last variant that takes any other string, as sent (`#[serde(untagged)]` is tried only after the named ones).
function openRustEnums(source: string): string {
  return OPEN_ENUMS.reduce(
    (out, name) =>
      replaceOnce(
        out,
        new RegExp(`(^pub enum ${escape(name)} \\{\\n[\\s\\S]*?\\n)(\\}\\n)`, "m"),
        "$1\n    /// A value this SDK does not know, sent by a newer Tron, kept as sent.\n    #[serde(untagged)]\n    Unknown(String),\n$2",
        `Rust enum ${name}`,
      ),
    source,
  );
}

// Python: `_missing_` turns any other string into a member outside the known ones, named UNKNOWN, holding the value as sent.
function openPythonEnums(source: string): string {
  const missing = [
    "",
    "    @classmethod",
    "    def _missing_(cls, value: Any) -> Any:",
    "        # A value this SDK does not know, sent by a newer Tron: kept as sent instead of failing the frame.",
    "        if not isinstance(value, str):",
    "            return None",
    "        member = object.__new__(cls)",
    '        member._name_ = "UNKNOWN"',
    "        member._value_ = value",
    "        return member",
  ].join("\n");
  return OPEN_ENUMS.reduce(
    (out, name) => replaceOnce(out, new RegExp(`(^class ${escape(name)}\\(Enum\\):\\n[\\s\\S]*?)(?=\\n\\n\\n)`, "m"), `$1\n${missing}`, `Python enum ${name}`),
    source,
  );
}

// TypeScript: the type admits any other string, and the runtime check accepts one for these enums only.
function openTypeScriptEnums(source: string): string {
  let out = replaceOnce(
    source,
    /^(    function transformEnum\(cases: string\[\], val: any\): any \{\n        if \(cases\.indexOf\(val\) !== -1\) return val;\n)/m,
    '$1        if (typeof val === "string" && openEnums.has(cases)) return val;\n',
    "TypeScript transformEnum",
  );
  out = replaceOnce(
    out,
    /^const typeMap: any = \{\n/m,
    "// Enums Tron adds values to without a new protocol version: a value this SDK does not know decodes as sent.\n" +
      "const openEnums = new WeakSet<string[]>();\n" +
      "function openEnum(cases: string[]): string[] {\n    openEnums.add(cases);\n    return cases;\n}\n\n" +
      "const typeMap: any = {\n",
    "TypeScript typeMap",
  );
  for (const name of OPEN_ENUMS) {
    out = replaceOnce(
      out,
      new RegExp(`^export type ${escape(name)} = (.*);$`, "m"),
      `export type ${name} = $1 | (string & {}); // any other string: a value this SDK does not know, sent by a newer Tron`,
      `TypeScript type ${name}`,
    );
    out = replaceOnce(out, new RegExp(`^(    "${escape(name)}": )\\[\\n([\\s\\S]*?)^    \\],$`, "m"), "$1openEnum([\n$2    ]),", `TypeScript typeMap entry ${name}`);
  }
  return out;
}

// C#: an `Unknown` member that the converter reads any other value as. quicktype suffixes a name that clashes with a property.
const DOTNET_OPEN_ENUMS = OPEN_ENUMS.map((name) => (name === "JobDeclarationRefusal" ? "JobDeclarationRefusalEnum" : name));
function openDotnetEnums(source: string): string {
  return DOTNET_OPEN_ENUMS.reduce((out, name) => {
    const opened = replaceOnce(out, new RegExp(`^(    public enum ${escape(name)} \\{ .*) \\};$`, "m"), "$1, Unknown };", `C# enum ${name}`);
    return replaceOnce(
      opened,
      new RegExp(`^            throw new Exception\\("Cannot unmarshal type ${escape(name)}"\\);$`, "m"),
      `            return ${name}.Unknown; // a value this SDK does not know, sent by a newer Tron`,
      `C# converter for ${name}`,
    );
  }, source);
}

// Go constants share one package scope, so quicktype prefixes a constant's name once a second enum has the same value.
// `CheckpointRefusal` did that to `WrongSecret`, which callers compare `ReportRejectedError.Reason` with: keep the name.
function keepGoConstantNames(source: string): string {
  return replaceOnce(
    source,
    /^(\tReportRejectionWrongSecret +ReportRejection = "wrong_secret"\n\)\n)/m,
    "$1\n// WrongSecret is ReportRejectionWrongSecret under the name earlier releases gave it.\nconst WrongSecret = ReportRejectionWrongSecret\n",
    "Go constant ReportRejectionWrongSecret",
  );
}

export const targets: Target[] = [
  {
    language: "rust",
    quicktypeLanguage: "rust",
    rendererOptions: { visibility: "public", "derive-debug": true, "derive-clone": true, "derive-partial-eq": true },
    directory: "packages/rust/src/generated",
    bindingsFile: "protocol.rs",
    versionFile: "protocol_version.rs",
    comment: "//",
    // quicktype writes an absent optional field as `null`; Tron's frames are
    // `deny_unknown_fields` and RunOutcome is exactly one of ok/err, so absent
    // optionals must be omitted rather than sent as null.
    postProcess: (source) =>
      openRustEnums(source.replace(/^(\s+)(pub \w+: Option<)/gm, '$1#[serde(skip_serializing_if = "Option::is_none")]\n$1$2')),
    versionSource: ({ protocol, document, channel }) =>
      `/// The runner protocol version this package speaks.\npub const PROTOCOL_VERSION: &str = ${JSON.stringify(protocol)};\n/// The version of the AsyncAPI document the bindings were generated from.\npub const PROTOCOL_DOCUMENT_VERSION: &str = ${JSON.stringify(document)};\n/// The path of the runner WebSocket, relative to Tron's base URL.\npub const RUNNER_CHANNEL_ADDRESS: &str = ${JSON.stringify(channel)};\n`,
  },
  {
    language: "python",
    quicktypeLanguage: "python",
    rendererOptions: { "python-version": "3.7" },
    directory: "packages/python/src/tron_runner/generated",
    bindingsFile: "protocol.py",
    versionFile: "protocol_version.py",
    comment: "#",
    postProcess: openPythonEnums,
    versionSource: ({ protocol, document, channel }) =>
      `PROTOCOL_VERSION = ${JSON.stringify(protocol)}  # the runner protocol version this package speaks\nPROTOCOL_DOCUMENT_VERSION = ${JSON.stringify(document)}  # the AsyncAPI document version the bindings were generated from\nRUNNER_CHANNEL_ADDRESS = ${JSON.stringify(channel)}  # the path of the runner WebSocket, relative to Tron's base URL\n`,
  },
  {
    language: "typescript",
    quicktypeLanguage: "typescript",
    rendererOptions: { "runtime-typecheck": true, "prefer-unions": true },
    directory: "packages/typescript/src/generated",
    bindingsFile: "protocol.ts",
    versionFile: "protocol-version.ts",
    comment: "//",
    postProcess: openTypeScriptEnums,
    versionSource: ({ protocol, document, channel }) =>
      `/** The runner protocol version this package speaks. */\nexport const PROTOCOL_VERSION = ${JSON.stringify(protocol)};\n/** The version of the AsyncAPI document the bindings were generated from. */\nexport const PROTOCOL_DOCUMENT_VERSION = ${JSON.stringify(document)};\n/** The path of the runner WebSocket, relative to Tron's base URL. */\nexport const RUNNER_CHANNEL_ADDRESS = ${JSON.stringify(channel)};\n`,
  },
  {
    language: "dotnet",
    quicktypeLanguage: "csharp",
    rendererOptions: { namespace: "Cruma.Tron.Runner.Generated", framework: "SystemTextJson", "array-type": "list" },
    directory: "packages/dotnet/src/Generated",
    bindingsFile: "Protocol.cs",
    versionFile: "ProtocolVersion.cs",
    comment: "//",
    // Same wire rule as Rust: an absent optional is omitted, never written as null. The bindings carry no
    // nullable annotations, so they opt out of the nullable context the hand-written package code is compiled in.
    postProcess: (source) =>
      openDotnetEnums(source)
        .replace(
          "new(JsonSerializerDefaults.General)\n        {\n",
          "new(JsonSerializerDefaults.General)\n        {\n            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,\n",
        )
        .replace("namespace Cruma.Tron.Runner.Generated\n{", "#nullable disable\n#pragma warning disable CS8632 // the converters use `?` annotations the disabled context does not recognise\n\nnamespace Cruma.Tron.Runner.Generated\n{"),
    versionSource: ({ protocol, document, channel }) =>
      `namespace Cruma.Tron.Runner.Generated\n{\n    public static class ProtocolVersion\n    {\n        /// <summary>The runner protocol version this package speaks.</summary>\n        public const string Current = ${JSON.stringify(protocol)};\n\n        /// <summary>The version of the AsyncAPI document the bindings were generated from.</summary>\n        public const string DocumentVersion = ${JSON.stringify(document)};\n\n        /// <summary>The path of the runner WebSocket, relative to Tron's base URL.</summary>\n        public const string ChannelAddress = ${JSON.stringify(channel)};\n    }\n}\n`,
  },
  {
    language: "go",
    quicktypeLanguage: "go",
    rendererOptions: { package: "generated" },
    directory: "packages/go/generated",
    bindingsFile: "protocol.go",
    versionFile: "protocol_version.go",
    comment: "//",
    // Same wire rule as Rust: an absent optional (a pointer field) is omitted, never written as null.
    postProcess: (source) => keepGoConstantNames(source.replace(/^(\s+\w+\s+\*[\w.]+\s+`json:"\w+)"`/gm, '$1,omitempty"`')),
    versionSource: ({ protocol, document, channel }) =>
      `package generated\n\n// ProtocolVersion is the runner protocol version this package speaks.\nconst ProtocolVersion = ${JSON.stringify(protocol)}\n\n// ProtocolDocumentVersion is the AsyncAPI document version the bindings were generated from.\nconst ProtocolDocumentVersion = ${JSON.stringify(document)}\n\n// RunnerChannelAddress is the path of the runner WebSocket, relative to Tron's base URL.\nconst RunnerChannelAddress = ${JSON.stringify(channel)}\n`,
  },
];
