//! Conformance checks for the cron grammar accepted by Tron.

use std::str::FromStr;

use cron::Schedule;
use serde::Deserialize;

#[derive(Debug, Deserialize)]
struct CronCase {
    expression: String,
    valid: bool,
}

#[test]
fn cron_cases_match_trons_parser() {
    // The one shared fixture, read from the repository root. It is not symlinked or copied into this package: the release archive
    // must not carry links, and the fixture has a single source of truth.
    let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../../conformance/cron/cases.json");
    let fixture =
        std::fs::read_to_string(&path).unwrap_or_else(|error| panic!("cannot read the shared cron fixture {}: {error}", path.display()));
    let cases: Vec<CronCase> = serde_json::from_str(&fixture).expect("cron conformance fixture must be valid JSON");

    assert!(!cases.is_empty(), "cron conformance fixture must not be empty");

    let mismatches: Vec<String> = cases
        .into_iter()
        .filter_map(|case| {
            let parsed = Schedule::from_str(&case.expression);
            (parsed.is_ok() != case.valid).then(|| format!("unexpected validity for cron expression {:?}: {parsed:?}", case.expression))
        })
        .collect();

    assert!(mismatches.is_empty(), "{}", mismatches.join("\n"));
}
