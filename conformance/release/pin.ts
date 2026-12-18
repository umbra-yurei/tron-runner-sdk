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
  umbraAuth: { directoryVariable: "UMBRA_AUTH_DIR", directory: "../umbra-auth", commit: "873deef712f6c0a3a0582d362d0aff772c043fcd" },
  crumaWebApi: { directoryVariable: "CRUMA_WEB_API_DIR", directory: "../cruma-web-api", commit: "f283f6d0de7f079010ba613d7f21f6cd4548773b" },
  crumaContracts: { directoryVariable: "CRUMA_CONTRACTS_DIR", directory: "../cruma-contracts", commit: "3952c98d79ebd3972c080b07e15827102de4cefd" },
};

export const POSTGRES_IMAGE = "docker.io/library/postgres:17-alpine";
