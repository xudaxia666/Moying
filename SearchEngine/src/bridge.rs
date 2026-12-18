//! 所有缓冲区归调用进程所有，指针只在一次调用内有效。宿主按句柄串行调用，禁止同时释放。
//! 查询不打开文件。负值表示失败，异常不得穿过 C ABI。
use crate::index::{Block, GROUPS};
use crate::query::Results;
use std::{
    panic::{catch_unwind, AssertUnwindSafe},
    slice,
    sync::{atomic::AtomicBool, Arc},
};

#[derive(Default)]
pub struct Engine {
    pub(crate) blocks: Vec<Arc<Block>>,
    pub(crate) rows: Results,
    pub(crate) total: usize,
    page: Vec<u8>,
}
pub(crate) fn guard(f: impl FnOnce() -> Result<i32, ()>) -> i32 {
    catch_unwind(AssertUnwindSafe(f))
        .map(|v| v.unwrap_or(-1))
        .unwrap_or(-2)
}
#[no_mangle]
pub extern "C" fn my_create() -> *mut Engine {
    Box::into_raw(Box::default())
}
#[no_mangle]
pub unsafe extern "C" fn my_destroy(ptr: *mut Engine) {
    if !ptr.is_null() {
        drop(Box::from_raw(ptr));
    }
}
pub(crate) unsafe fn input<'a>(ptr: *const u8, len: i32) -> Result<&'a [u8], ()> {
    if len == 0 {
        return Ok(&[]);
    }
    if len < 0 || ptr.is_null() {
        return Err(());
    }
    Ok(slice::from_raw_parts(ptr, len as usize))
}
#[no_mangle]
pub unsafe extern "C" fn my_set(ptr: *mut Engine, id: u32, data: *const u8, len: i32) -> i32 {
    guard(|| {
        let engine = ptr.as_mut().ok_or(())?;
        let i = id as usize;
        if i > engine.blocks.len() || i >= 1_000_000 {
            return Err(());
        }
        let b = Block::read(input(data, len)?)?;
        let n = engine.total - engine.blocks.get(i).map_or(0, |v| v.data.len()) + b.data.len();
        if n > i32::MAX as usize {
            return Err(());
        }
        // 完整解析并检查容量后才替换，旧查询结果的行号不能指向新块。
        engine.rows = Results::default();
        if i == engine.blocks.len() {
            engine.blocks.push(Arc::new(b));
        } else {
            engine.blocks[i] = Arc::new(b);
        }
        engine.total = n;
        Ok(n as i32)
    })
}
#[no_mangle]
pub unsafe extern "C" fn my_search(
    ptr: *mut Engine,
    query: *const u8,
    len: i32,
    kind: i32,
    names_only: i32,
    names: *mut i32,
) -> i32 {
    guard(|| {
        let engine = ptr.as_mut().ok_or(())?;
        let text = std::str::from_utf8(input(query, len)?).map_err(|_| ())?;
        if text.contains('\0') || len > 131072 {
            return Err(());
        }
        let out = names.as_mut().ok_or(())?;
        engine.rows = Results::query(
            &engine.blocks,
            text,
            kind.try_into()?,
            names_only != 0,
            &AtomicBool::new(false),
        )?;
        *out = engine.rows.names as i32;
        Ok(engine.rows.total as i32)
    })
}

#[no_mangle]
pub unsafe extern "C" fn my_page(
    ptr: *mut Engine,
    first: u32,
    take: u32,
    buf: *mut u8,
    capacity: i32,
) -> i32 {
    guard(|| {
        let e = ptr.as_mut().ok_or(())?;
        if buf.is_null() || capacity < 0 || take > 256 || first > e.rows.total {
            return Err(());
        }
        e.page.clear();
        for i in first..(first + take).min(e.rows.total) {
            let (b, n) = e.rows.at(i).ok_or(())?;
            e.blocks[b].write_row(n, &mut e.page);
        }
        let size = i32::try_from(e.page.len()).map_err(|_| ())?;
        if capacity >= size {
            std::ptr::copy_nonoverlapping(e.page.as_ptr(), buf, e.page.len());
        }
        Ok(size)
    })
}

// 对照测试只传位置，不把数百万条路径再复制回托管堆。
#[no_mangle]
pub unsafe extern "C" fn my_ids(
    ptr: *const Engine,
    first: u32,
    values: *mut u64,
    count: u32,
) -> i32 {
    guard(|| {
        let engine = ptr.as_ref().ok_or(())?;
        if values.is_null() || count > 65536 || first > engine.rows.total {
            return Err(());
        }
        let n = count.min(engine.rows.total - first);
        for j in 0..n {
            let (b, k) = engine.rows.at(first + j).ok_or(())?;
            let (g, entry) = engine.blocks[b].locate(k);
            values
                .add(j as usize)
                .write((((b * GROUPS + g) as u64) << 32) | entry as u64);
        }
        Ok(n as i32)
    })
}
