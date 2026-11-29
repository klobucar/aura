//! What this binary is: the project version and the commit it was built from.
//!
//! The commit comes from `AURA_BUILD_COMMIT` at compile time, which the
//! release workflow and the Dockerfile set to the short hash. A plain
//! `cargo build` leaves it unset and reports the version alone; the build
//! script doesn't shell out to git, so builds without a checkout (Docker,
//! crates) behave the same.

/// The project version, shared by the server and both clients.
pub const VERSION: &str = env!("CARGO_PKG_VERSION");

/// Short commit hash, when the build set `AURA_BUILD_COMMIT`.
pub const COMMIT: Option<&str> = match option_env!("AURA_BUILD_COMMIT") {
    Some(c) if !c.is_empty() => Some(c),
    _ => None,
};

/// `0.1.0 (a1b2c3d)`, or `0.1.0` without a commit.
pub fn version_line() -> String {
    match COMMIT {
        Some(commit) => format!("{VERSION} ({commit})"),
        None => VERSION.to_string(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn version_line_starts_with_the_version() {
        assert!(version_line().starts_with(VERSION));
        match COMMIT {
            Some(c) => assert_eq!(version_line(), format!("{VERSION} ({c})")),
            None => assert_eq!(version_line(), VERSION),
        }
    }
}
