// The Tron the release run proves the SDKs against. The pin is four commits (Tron and the three sibling repositories its
// Cargo path-dependencies live in), because Tron's own lockfile cannot pin a path dependency. Move it to the Tron the
// release targets, and say so in the commit: this is the Tron that ships today, so an SDK that works here works in production.
export interface Revision {
  /** Environment variable naming a checkout of the repository; the directory defaults to `directory` next to this repository. */
  directoryVariable: string;
  directory: string;
  /** Full commit hash. */
  commit: string;
}

export interface TronPin {
  /** Human-readable name of what `tron.commit` is, for the log. */
  describes: string;
  tron: Revision;
  umbraAuth: Revision;
  crumaWebApi: Revision;
  crumaContracts: Revision;
}

export const TRON_PIN: TronPin = {
  describes: "Tron v0.1.35, the release production runs and the first release that takes manual declarations",
  tron: { directoryVariable: "TRON_DIR", directory: "../tron", commit: "0595d8c1899098389f4c39fae4027a5d0443a528" },
  umbraAuth: { directoryVariable: "UMBRA_AUTH_DIR", directory: "../umbra-auth", commit: "0a0f04f543978c9aceba878e3a5c3e0745121bb0" },
  crumaWebApi: { directoryVariable: "CRUMA_WEB_API_DIR", directory: "../cruma-web-api", commit: "f283f6d0de7f079010ba613d7f21f6cd4548773b" },
  crumaContracts: { directoryVariable: "CRUMA_CONTRACTS_DIR", directory: "../cruma-contracts", commit: "9bb3b3c00ff5b2a735bc65b68ffb2c1b7faf7d63" },
};

export const POSTGRES_IMAGE = "docker.io/library/postgres:17-alpine";
