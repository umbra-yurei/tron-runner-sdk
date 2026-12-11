// Reads a release archive's entries with a tar reader and reports what would make extraction unreliable: a path that appears
// twice, or an entry that is a link. The release tree holds regular files and directories only.
import { list } from "tar";

export async function archiveProblems(archive: string): Promise<string[]> {
  const seen = new Set<string>();
  const problems: string[] = [];
  await list({
    file: archive,
    onEntry: (entry) => {
      const path = entry.path.replace(/\/$/, "");
      if (seen.has(path)) problems.push(`duplicate path ${path}`);
      seen.add(path);
      if (entry.type === "SymbolicLink" || entry.type === "Link") problems.push(`${entry.type} ${path} -> ${entry.linkpath}: the release tree must hold regular files only`);
    },
  });
  return problems;
}

export async function assertArchiveIsExtractable(archive: string): Promise<void> {
  const problems = await archiveProblems(archive);
  if (problems.length > 0) throw new Error(`the release archive cannot be extracted reliably:\n${problems.join("\n")}`);
}
