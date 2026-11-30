// The Tron the release run proves the SDKs against. The pin is four commits (Tron and the three sibling repositories its
// Cargo path-dependencies live in), because Tron's own lockfile cannot pin a path dependency. Move it to the Tron the
// release targets, and say so in the commit: this is the Tron that ships today, so an SDK that works here works in production.
//
// Exception while runner labels land: the pin is Tron `main` with the runner-label protocol, which runs ahead of production
// (production runs a Tron without labels). The SDK label release re-aligns it with the Tron it deploys, and removes this note.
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
  describes: "Tron main with runner labels (ahead of production until the SDK label release)",
  tron: { directoryVariable: "TRON_DIR", directory: "../tron", commit: "ee49955b8d29d7c056ebd2f6120c443347f07163" },
  umbraAuth: { directoryVariable: "UMBRA_AUTH_DIR", directory: "../umbra-auth", commit: "873deef712f6c0a3a0582d362d0aff772c043fcd" },
  crumaWebApi: { directoryVariable: "CRUMA_WEB_API_DIR", directory: "../cruma-web-api", commit: "14fae65113c2822c85e0d69790c62d32ae40130b" },
  crumaContracts: { directoryVariable: "CRUMA_CONTRACTS_DIR", directory: "../cruma-contracts", commit: "3952c98d79ebd3972c080b07e15827102de4cefd" },
};

export const POSTGRES_IMAGE = "docker.io/library/postgres:17-alpine";
