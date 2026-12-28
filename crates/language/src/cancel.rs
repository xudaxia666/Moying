use anyhow::{ensure, Result};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    Arc,
};
pub type Cancel = Arc<AtomicBool>;
pub fn token() -> Cancel {
    Arc::new(AtomicBool::new(false))
}
pub fn check(cancel: &AtomicBool) -> Result<()> {
    ensure!(!cancel.load(Ordering::Acquire), "已取消");
    Ok(())
}
