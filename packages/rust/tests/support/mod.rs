//! What every async test in this crate shares.
use std::{future::Future, time::Duration};

/// The longest any one test may take. The whole suite finishes in about a second; this leaves room for a loaded host.
pub const TEST_LIMIT: Duration = Duration::from_secs(60);

/// Runs a test's body and fails it once it has taken longer than [`TEST_LIMIT`].
///
/// A scripted Tron that never answers leaves an await open forever: `Runner::stop` waits for every report to be
/// recorded, and a socket read waits for the next frame. Without a limit such a test does not fail, it hangs, and
/// `cargo test` with it.
pub async fn within<T>(body: impl Future<Output = T>) -> T {
    tokio::time::timeout(TEST_LIMIT, body).await.unwrap_or_else(|_| {
        panic!("the test took longer than {TEST_LIMIT:?}: an await never completed (did the scripted Tron record every report?)")
    })
}
