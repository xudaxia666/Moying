pub use language::rules::*;
pub fn save(path: &std::path::Path, rules: &[Rule], backup: bool) -> anyhow::Result<()> {
    platform::storage::atomic_write(path, &serialize(rules)?, backup)
}
